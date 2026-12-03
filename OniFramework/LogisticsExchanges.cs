using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using HarmonyLib;
using KSerialization;
using UnityEngine;

namespace OniFramework.Logistics
{
	/// <summary>Explicit values: saved in the logistics blob.</summary>
	public enum ExchangeState : byte
	{
		Requested = 1,
		InTransit = 2,
		Exchanged = 3,
		Delivered = 4,
		Rejected = 5,
		Cancelled = 6
	}

	/// <summary>What a bound rocket does at every arrival at its partner. Selects one barter row.</summary>
	public sealed class StandingExchange
	{
		public string PartnerId;
		public CargoKey PartnerReceives;
		public CargoKey PartnerGives;

		/// <summary>A cap below the row's MaxLotKg; the default is everything aboard.</summary>
		public float LotKg = float.PositiveInfinity;

		public StandingExchange Clone()
		{
			return (StandingExchange)MemberwiseClone();
		}
	}

	public sealed class ExchangeRequest
	{
		public long ExchangeId { get; }
		public string PartnerId { get; }

		/// <summary>KPrefabID.InstanceID of the Clustercraft (saved; never GetInstanceID).</summary>
		public int CraftId { get; }
		public StandingExchange Terms { get; }

		public ExchangeRequest(long exchangeId, string partnerId, int craftId, StandingExchange terms)
		{
			ExchangeId = exchangeId;
			PartnerId = partnerId;
			CraftId = craftId;
			Terms = terms;
		}
	}

	/// <summary>
	/// What a commit may touch: the craft's cargo bays, and game time (GameClock, never the wall
	/// clock). Bays are visited in module order, so every lockstep peer moves the same kg through
	/// the same bays.
	/// </summary>
	public sealed class ExchangeContext
	{
		public readonly struct Taken
		{
			public Storage Bay { get; }
			public CargoLine Line { get; }

			public Taken(Storage bay, CargoLine line)
			{
				Bay = bay;
				Line = line;
			}
		}

		private readonly List<CargoBayCluster> bays;

		// Where a traded duplicant arrives: the craft's interior door, or InvalidCell for a craft with no interior.
		private int arrivalCell = Grid.InvalidCell;

		public IReadOnlyList<CargoBayCluster> CraftBays { get { return bays; } }
		public float GameTimeSeconds { get; }

		public ExchangeContext(IEnumerable<CargoBayCluster> bays, float gameTimeSeconds)
		{
			this.bays = new List<CargoBayCluster>(bays);
			GameTimeSeconds = gameTimeSeconds;
		}

		public static ExchangeContext ForCraft(Clustercraft craft)
		{
			List<CargoBayCluster> list = new List<CargoBayCluster>();
			if (craft != null && craft.ModuleInterface != null)
			{
				foreach (Ref<RocketModuleCluster> m in craft.ModuleInterface.ClusterModules)
				{
					RocketModuleCluster module = m.Get();
					CargoBayCluster bay = module != null ? module.GetComponent<CargoBayCluster>() : null;
					if (bay != null && bay.storage != null)
					{
						list.Add(bay);
					}
				}
			}
			return new ExchangeContext(list, GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f)
			{
				arrivalCell = InteriorDoorCell(craft),
			};
		}

		/// <summary>
		/// The duplicant key (the Bionic prefab, BionicMinionConfig.ID). A
		/// duplicant is never cargo; one bought at a partner is printed into the trading craft's interior at commit, with random
		/// stats, as the Telepad prints one (Telepad.OnAcceptDelivery). The rocket never sells one.
		/// A trader sells only bionic duplicants, never human ones.
		/// </summary>
		public static bool IsDuplicant(CargoKey key)
		{
			return !key.IsElement && key.Id == new Tag(BionicMinionConfig.ID);
		}

		/// <summary>
		/// Whether a duplicant row is offered: only with DLC3 active in this save, the only case in which the bionic prefab
		/// exists (BionicMinionConfig; Game.IsDlcActiveForCurrentSave). Without it the row is not
		/// listed, takes no lot and prints nothing.
		/// </summary>
		internal static bool DuplicantsOffered
		{
			get { return Game.Instance != null && Game.IsDlcActiveForCurrentSave(DlcManager.DLC3_ID); }
		}

		private static int InteriorDoorCell(Clustercraft craft)
		{
			WorldContainer interior = craft != null ? craft.GetComponent<WorldContainer>() : null;
			if (interior == null)
			{
				return Grid.InvalidCell;
			}
			foreach (ClustercraftInteriorDoor door in Components.ClusterCraftInteriorDoors.Items)
			{
				if (door != null && door.GetMyWorldId() == interior.id)
				{
					return Grid.PosToCell(door);
				}
			}
			return Grid.InvalidCell;
		}

		/// <summary>
		/// The bay type that carries <paramref name="key"/>. An element goes by its state. A prefab
		/// goes in Solids when it is a pickupable item with a PrimaryElement (a seed, a meal, an
		/// egg); a creature or a duplicant is never solid cargo, so it gets null (no bay).
		/// </summary>
		public static CargoBay.CargoType? BayTypeFor(CargoKey key)
		{
			Element e = key.Element;
			if (e == null)
			{
				return PrefabUnitKg(key) > 0f ? CargoBay.CargoType.Solids : (CargoBay.CargoType?)null;
			}
			if (e.IsLiquid)
			{
				return CargoBay.CargoType.Liquids;
			}
			if (e.IsGas)
			{
				return CargoBay.CargoType.Gasses;
			}
			return CargoBay.CargoType.Solids;
		}

		/// <summary>True only for two element keys of one bay type; a prefab side is never counted as sharing room.</summary>
		public bool SameBays(CargoKey a, CargoKey b)
		{
			if (!a.IsElement || !b.IsElement)
			{
				return false;
			}
			CargoBay.CargoType? ta = BayTypeFor(a);
			return ta.HasValue && ta == BayTypeFor(b);
		}

		/// <summary>kg of an element aboard; whole tradeable units of a prefab.</summary>
		public float MassAboard(CargoKey key)
		{
			float kg = 0f;
			foreach (CargoBayCluster bay in Matching(key))
			{
				kg += key.IsElement ? bay.storage.GetMassAvailable(key.Id) : TradeableUnits(bay.storage, key.Id);
			}
			return kg;
		}

		/// <summary>kg of room for an element; whole units of room for a prefab.</summary>
		public float FreeCapacityFor(CargoKey key)
		{
			if (IsDuplicant(key))
			{
				// One a commit: the row's lot rounds to one whole duplicant.
				return Grid.IsValidCell(arrivalCell) && DuplicantsOffered ? 1f : 0f;
			}
			float kg = 0f;
			foreach (CargoBayCluster bay in Matching(key))
			{
				kg += RoomFor(bay, key);
			}
			return kg;
		}

		/// <summary>
		/// Removes up to <paramref name="kg"/> of <paramref name="key"/>, bay by bay, with each
		/// slice's K and germs. For a prefab the amount is whole units, and a mutant or unanalysed
		/// seed is never taken, so a subspecies is never sold as the base seed.
		/// </summary>
		public List<Taken> TakeFromBays(CargoKey key, float kg)
		{
			List<Taken> taken = new List<Taken>();
			float left = key.IsElement ? kg : (float)Math.Floor(kg + 1e-4f);
			foreach (CargoBayCluster bay in Matching(key))
			{
				if (left <= 0f)
				{
					break;
				}
				if (!key.IsElement)
				{
					CargoLine units = TakeUnits(bay.storage, key, left);
					if (units.Kg > 0f)
					{
						taken.Add(new Taken(bay.storage, units));
						left -= units.Kg;
					}
					continue;
				}
				float here = Math.Min(left, bay.storage.GetMassAvailable(key.Id));
				if (here <= 0f)
				{
					continue;
				}
				bay.storage.ConsumeAndGetDisease(key.Id, here, out float consumed, out Klei.SimUtil.DiseaseInfo disease,
					out float temperature);
				if (consumed > 0f)
				{
					taken.Add(new Taken(bay.storage, new CargoLine(key, consumed, temperature, disease.idx, disease.count)));
					left -= consumed;
				}
			}
			return taken;
		}

		/// <summary>Returns removed slices to the bays they came from.</summary>
		public void PutBack(List<Taken> taken)
		{
			foreach (Taken t in taken)
			{
				AddLine(t.Bay, t.Line);
			}
		}

		/// <summary>
		/// Adds <paramref name="line"/> bay by bay up to each bay's remaining capacity; returns the
		/// kg placed (whole units for a prefab).
		/// </summary>
		public float AddToBays(CargoLine line)
		{
			if (IsDuplicant(line.Key))
			{
				return DeliverDuplicant(line);
			}
			float left = line.Kg;
			int germsLeft = line.DiseaseCount;
			foreach (CargoBayCluster bay in Matching(line.Key))
			{
				if (left <= 0f)
				{
					break;
				}
				float here = Math.Min(left, RoomFor(bay, line.Key));
				if (!line.Key.IsElement)
				{
					here = (float)Math.Floor(here + 1e-4f);
				}
				if (here <= 0f)
				{
					continue;
				}
				CargoLine slice = here >= left
					? new CargoLine(line.Key, left, line.TemperatureK, line.DiseaseIdx, germsLeft)
					: line.Slice(here);
				AddLine(bay.storage, slice);
				left -= slice.Kg;
				germsLeft -= slice.DiseaseCount;
			}
			return line.Kg - Math.Max(0f, left);
		}

		public static float TotalKg(List<Taken> taken)
		{
			float kg = 0f;
			foreach (Taken t in taken)
			{
				kg += t.Line.Kg;
			}
			return kg;
		}

		/// <summary>The removed slices as one line, mixed the way a storage would mix them.</summary>
		public static CargoLine Aggregate(CargoKey key, List<Taken> taken)
		{
			CargoLine sum = new CargoLine(key, 0f, 0f, byte.MaxValue, 0);
			foreach (Taken t in taken)
			{
				sum = CargoLine.Merge(sum, t.Line);
			}
			return sum;
		}

		private static readonly Tag[] NotSolidCargo = { GameTags.Creature, GameTags.BagableCreature, GameTags.DupeBrain };

		// A mutant seed shares its base seed's prefab tag (MutantPlant adds MutatedSeed);
		// trading it as a unit of that tag would flatten its subspecies.
		private static readonly Tag[] NotTradeable = { GameTags.MutatedSeed, GameTags.UnidentifiedSeed };

		/// <summary>kg per unit of a prefab key that rides as solid cargo, or 0 when it cannot.</summary>
		internal static float PrefabUnitKg(CargoKey key)
		{
			if (key.IsElement)
			{
				return 0f;
			}
			GameObject prefab = Assets.TryGetPrefab(key.Id);
			if (prefab == null || prefab.GetComponent<Pickupable>() == null || prefab.HasAnyTags(NotSolidCargo))
			{
				return 0f;
			}
			PrimaryElement pe = prefab.GetComponent<PrimaryElement>();
			return pe != null && pe.MassPerUnit > 0f ? pe.MassPerUnit : 0f;
		}

		private static float RoomFor(CargoBayCluster bay, CargoKey key)
		{
			float kg = Math.Max(0f, bay.RemainingCapacity);
			if (key.IsElement)
			{
				return kg;
			}
			float unitKg = PrefabUnitKg(key);
			return unitKg > 0f ? (float)Math.Floor(kg / unitKg + 1e-4f) : 0f;
		}

		private static bool Tradeable(GameObject go, Tag id)
		{
			return go != null && go.HasTag(id) && !go.HasAnyTags(NotTradeable);
		}

		private static float TradeableUnits(Storage storage, Tag id)
		{
			float units = 0f;
			foreach (GameObject go in storage.items)
			{
				if (Tradeable(go, id))
				{
					units += go.GetComponent<PrimaryElement>().Units;
				}
			}
			return (float)Math.Floor(units + 1e-4f);
		}

		/// <summary>
		/// Storage.ConsumeAndGetDisease restricted to tradeable items:
		/// units come off item by item with their K and germs, and an emptied item is destroyed.
		/// </summary>
		private static CargoLine TakeUnits(Storage storage, CargoKey key, float units)
		{
			float left = units;
			float consumed = 0f;
			float temperature = 0f;
			Klei.SimUtil.DiseaseInfo disease = Klei.SimUtil.DiseaseInfo.Invalid;
			List<GameObject> emptied = null;
			for (int i = 0; i < storage.items.Count && left > 0f; i++)
			{
				GameObject go = storage.items[i];
				if (!Tradeable(go, key.Id))
				{
					continue;
				}
				PrimaryElement pe = go.GetComponent<PrimaryElement>();
				float here = Math.Min(pe.Units, left);
				if (here <= 0f)
				{
					continue;
				}
				temperature = Klei.SimUtil.CalculateFinalTemperature(consumed, temperature, here, pe.Temperature);
				Klei.SimUtil.DiseaseInfo part = Klei.SimUtil.GetPercentOfDisease(pe, here / pe.Units);
				disease = Klei.SimUtil.CalculateFinalDiseaseInfo(disease, part);
				pe.Units -= here;
				pe.ModifyDiseaseCount(-part.count, "Logistics.TakeUnits");
				left -= here;
				consumed += here;
				if (pe.Units <= 0f && !pe.KeepZeroMassObject)
				{
					(emptied ?? (emptied = new List<GameObject>())).Add(go);
				}
				storage.Trigger((int)GameHashes.OnStorageChange, go);
			}
			if (emptied != null)
			{
				foreach (GameObject go in emptied)
				{
					storage.items.Remove(go);
					Util.KDestroyGameObject(go);
				}
			}
			return new CargoLine(key, consumed, temperature, disease.idx, disease.count);
		}

		/// <summary>
		/// Prints one bionic duplicant at the craft's interior door (MinionStartingStats.Deliver)
		/// and returns 1, or 0 when the craft has no interior or DLC3 is not active. The model-picking constructor still runs
		/// GenerateStats, so a prefix on it still applies. A duplicant is not made of the line's mass: the ledger counts it
		/// in units only, and nothing is placed for any part of a unit.
		/// </summary>
		private float DeliverDuplicant(CargoLine line)
		{
			if (line.Kg < 1f - 1e-4f || !Grid.IsValidCell(arrivalCell) || !DuplicantsOffered)
			{
				return 0f;
			}
			new MinionStartingStats(BionicMinionConfig.MODEL, is_starter_minion: false).Deliver(Grid.CellToPosCBC(arrivalCell, Grid.SceneLayer.Move));
			return 1f;
		}

		private static void AddLine(Storage storage, CargoLine line)
		{
			if (line.Kg <= 0f)
			{
				return;
			}
			Element e = line.Key.Element;
			if (e != null)
			{
				storage.AddElement(e.id, line.Kg, line.TemperatureK, line.DiseaseIdx, line.DiseaseCount);
				return;
			}
			// A prefab line is whole units: one stack, as a storage holds them (Store absorbs it
			// into a matching stack already aboard). A prefab that never stacks (no EntitySplitter: an egg
			// is one unit per object) arrives as one object per unit
			// instead, so 4 eggs are 4 eggs that hatch 4 critters, not one egg of 4 units.
			GameObject prefab = Assets.TryGetPrefab(line.Key.Id);
			if (prefab == null)
			{
				return;
			}
			int objects = prefab.GetComponent<EntitySplitter>() == null ? (int)Math.Floor(line.Kg + 1e-4f) : 1;
			if (objects < 1)
			{
				return;
			}
			float units = objects == 1 ? line.Kg : 1f;
			int germsEach = line.DiseaseCount / objects;
			for (int i = 0; i < objects; i++)
			{
				GameObject go = Util.KInstantiate(prefab, storage.transform.GetPosition());
				go.SetActive(true);
				PrimaryElement pe = go.GetComponent<PrimaryElement>();
				pe.Units = units;
				pe.Temperature = line.TemperatureK;
				pe.ModifyDiseaseCount(-pe.DiseaseCount, "Logistics.AddLine");
				// The first object carries the remainder, so no germ is made or lost.
				int germs = i == 0 ? line.DiseaseCount - germsEach * (objects - 1) : germsEach;
				if (line.DiseaseIdx != byte.MaxValue && germs > 0)
				{
					pe.AddDisease(line.DiseaseIdx, germs, "Logistics.AddLine");
				}
				storage.Store(go, true);
			}
		}

		private IEnumerable<CargoBayCluster> Matching(CargoKey key)
		{
			CargoBay.CargoType? type = BayTypeFor(key);
			if (!type.HasValue)
			{
				yield break;
			}
			GameObject prefab = key.IsElement ? null : Assets.TryGetPrefab(key.Id);
			foreach (CargoBayCluster bay in bays)
			{
				if (bay.storageType != type.Value)
				{
					continue;
				}
				// A prefab rides only in a bay whose filter lists one of its tags
				// (STORAGE_SOLID_CARGO_BAY has Seed), or when it is a plantable
				// seed: a seed registered as food (Sleet Wheat Grain, ColdWheatConfig) carries Edible and
				// CropSeed but no Seed tag (EntityTemplates), and the bay filter is the non-edible list
				// (STORAGEFILTERS). Such a stack is dropped at the bay if the player edits the bay's
				// filter, as vanilla drops any item its filter does not accept (TreeFilterable).
				if (prefab != null && prefab.GetComponent<PlantableSeed>() == null
					&& (bay.storage.storageFilters == null || !prefab.HasAnyTags(bay.storage.storageFilters)))
				{
					continue;
				}
				yield return bay;
			}
		}
	}

	public readonly struct ExchangeResult
	{
		private static readonly CargoLine[] None = new CargoLine[0];

		public bool Committed { get; }
		public string RejectReason { get; }

		/// <summary>Left the rocket into the partner.</summary>
		public IReadOnlyList<CargoLine> Exported { get; }

		/// <summary>Left the partner into the rocket.</summary>
		public IReadOnlyList<CargoLine> Imported { get; }

		private ExchangeResult(bool committed, string reason, IReadOnlyList<CargoLine> exported,
			IReadOnlyList<CargoLine> imported)
		{
			Committed = committed;
			RejectReason = reason;
			Exported = exported ?? None;
			Imported = imported ?? None;
		}

		public static ExchangeResult Commit(IReadOnlyList<CargoLine> exported, IReadOnlyList<CargoLine> imported)
		{
			return new ExchangeResult(true, null, exported, imported);
		}

		public static ExchangeResult Reject(string reason)
		{
			return new ExchangeResult(false, reason, null, null);
		}
	}

	/// <summary>One exchange's record. Read-only to consumers.</summary>
	public sealed class Exchange
	{
		public long Id { get; internal set; }
		public string PartnerId { get; internal set; }
		public int CraftId { get; internal set; }

		/// <summary>The pad the craft launched from (KPrefabID.InstanceID), or InvalidInstanceID.</summary>
		public int HomePadId { get; internal set; } = KPrefabID.InvalidInstanceID;
		public ExchangeState State { get; internal set; }
		public string RejectReason { get; internal set; }
		public IReadOnlyList<CargoLine> Exported { get; internal set; } = new CargoLine[0];
		public IReadOnlyList<CargoLine> Imported { get; internal set; } = new CargoLine[0];

		/// <summary>Game seconds (GameClock); -1 until reached.</summary>
		public float RequestedAt { get; internal set; } = -1f;
		public float ExchangedAt { get; internal set; } = -1f;
		public float DeliveredAt { get; internal set; } = -1f;
	}

	/// <summary>
	/// Exchanges between bound rockets and partners. Lifecycle: a launch of a bound craft whose
	/// destination is its partner's anchor makes one exchange, Requested then InTransit; arrival
	/// at the anchor commits it, Exchanged or Rejected; landing at a registered endpoint makes an
	/// Exchanged one Delivered. Unbinding, or landing without having arrived, cancels it. There
	/// is no Route type [D12 A]: vanilla Repeat plus the pad's trigger port makes a standing route.
	///
	/// DETERMINISM (D11 A): every mutation runs inside a sim callback and reads only saved state
	/// and GameClock. Ids are a saved monotonic counter and a commit runs only from InTransit, so
	/// a replayed commit is a no-op. <see cref="Bind"/> and <see cref="Unbind"/> are PLAYER
	/// COMMANDS: under multiplayer they must reach every peer as lockstep commands.
	/// </summary>
	public static class Exchanges
	{
		internal sealed class Binding
		{
			public int CraftId;
			public StandingExchange Terms;
			public long CurrentExchangeId;
		}

		internal static readonly SortedDictionary<long, Exchange> all = new SortedDictionary<long, Exchange>();
		internal static readonly Dictionary<int, Binding> bindings = new Dictionary<int, Binding>();
		internal static long nextId = 1;

		public static event Action<Exchange, ExchangeState, ExchangeState> ExchangeStateChanged;
		public static event Action<Exchange> CargoExchanged;

		/// <summary>Binds <paramref name="craft"/> to standing terms. Creates no exchange. Rebinding replaces the terms.</summary>
		public static RocketCarrier Bind(Clustercraft craft, StandingExchange terms)
		{
			if (craft == null)
			{
				throw new ArgumentNullException("craft");
			}
			if (terms == null || string.IsNullOrEmpty(terms.PartnerId))
			{
				throw new ArgumentException("Exchanges.Bind needs terms with a PartnerId");
			}
			int id = CraftId(craft);
			if (id == KPrefabID.InvalidInstanceID)
			{
				throw new InvalidOperationException("Exchanges.Bind: craft has no KPrefabID");
			}
			if (!bindings.TryGetValue(id, out Binding b))
			{
				b = new Binding { CraftId = id };
				bindings[id] = b;
			}
			b.Terms = terms.Clone();
			return Attach(craft, b);
		}

		/// <summary>
		/// Puts the carrier on the craft and makes it listen now. A KMonoBehaviour added at run time
		/// gets OnSpawn (where the carrier subscribes) only from Unity's Start, a frame later, so a
		/// launch in the same frame as the bind would fire RocketLaunched at nobody and open no exchange.
		/// Spawn is Klei's own entry and runs once.
		/// </summary>
		internal static RocketCarrier Attach(Clustercraft craft, Binding b)
		{
			RocketCarrier carrier = craft.gameObject.AddOrGet<RocketCarrier>();
			carrier.binding = b;
			if (craft.isSpawned && !carrier.isSpawned)
			{
				carrier.Spawn();
			}
			return carrier;
		}

		public static void Unbind(Clustercraft craft)
		{
			int id = CraftId(craft);
			if (!bindings.TryGetValue(id, out Binding b))
			{
				return;
			}
			Exchange current = Get(b.CurrentExchangeId);
			if (current != null && (current.State == ExchangeState.Requested || current.State == ExchangeState.InTransit))
			{
				SetState(current, ExchangeState.Cancelled);
			}
			bindings.Remove(id);
			RocketCarrier carrier = craft.GetComponent<RocketCarrier>();
			if (carrier != null)
			{
				UnityEngine.Object.Destroy(carrier);
			}
		}

		public static Exchange Get(long id)
		{
			return all.TryGetValue(id, out Exchange x) ? x : null;
		}

		public static IReadOnlyList<Exchange> ForPartner(string partnerId)
		{
			List<Exchange> list = new List<Exchange>();
			foreach (Exchange x in all.Values)
			{
				if (x.PartnerId == partnerId)
				{
					list.Add(x);
				}
			}
			return list;
		}

		public static IReadOnlyList<Exchange> ForCraft(int craftId)
		{
			List<Exchange> list = new List<Exchange>();
			foreach (Exchange x in all.Values)
			{
				if (x.CraftId == craftId)
				{
					list.Add(x);
				}
			}
			return list;
		}

		public static StandingExchange TermsFor(int craftId)
		{
			return bindings.TryGetValue(craftId, out Binding b) ? b.Terms.Clone() : null;
		}

		internal static int CraftId(Component c)
		{
			KPrefabID id = c != null ? c.GetComponent<KPrefabID>() : null;
			return id != null ? id.InstanceID : KPrefabID.InvalidInstanceID;
		}

		internal static Exchange Open(Binding b, int homePadId, float now)
		{
			Exchange x = new Exchange
			{
				Id = nextId++,
				PartnerId = b.Terms.PartnerId,
				CraftId = b.CraftId,
				HomePadId = homePadId,
				State = ExchangeState.Requested,
				RequestedAt = now
			};
			all[x.Id] = x;
			b.CurrentExchangeId = x.Id;
			ExchangeStateChanged?.Invoke(x, 0, ExchangeState.Requested);
			return x;
		}

		internal static void SetState(Exchange x, ExchangeState to)
		{
			ExchangeState from = x.State;
			if (from == to)
			{
				return;
			}
			x.State = to;
			ExchangeStateChanged?.Invoke(x, from, to);
		}

		internal static void Committed(Exchange x, ExchangeResult result, float now)
		{
			x.ExchangedAt = now;
			if (result.Committed)
			{
				x.Exported = result.Exported;
				x.Imported = result.Imported;
				SetState(x, ExchangeState.Exchanged);
				CargoExchanged?.Invoke(x);
			}
			else
			{
				x.RejectReason = result.RejectReason;
				SetState(x, ExchangeState.Rejected);
			}
		}

		internal static void ResetForGame()
		{
			all.Clear();
			bindings.Clear();
			nextId = 1;
		}
	}

	/// <summary>
	/// The exchange side of a bound craft, AddOrGet on the Clustercraft by <see cref="Exchanges.Bind"/>.
	/// Not saved by the game (it is not in the craft prefab); the logistics blob holds the binding
	/// and the component is re-attached on load, keyed by the craft's KPrefabID.InstanceID.
	/// It listens on the craft's own EventSystem: <c>RocketClusterDestinationSelector</c> fires
	/// ClusterDestinationReached through <c>CraftModuleInterface.TriggerEventOnCraftAndRocket</c>
	/// before Repeat's return trip is set up, so the swap is synchronous in that call [D2 A].
	/// </summary>
	[SkipSaveFileSerialization]
	public sealed class RocketCarrier : KMonoBehaviour
	{
		internal Exchanges.Binding binding;

		private static readonly EventSystem.IntraObjectHandler<RocketCarrier> OnLaunchDelegate =
			new EventSystem.IntraObjectHandler<RocketCarrier>((c, data) => c.OnLaunch());
		private static readonly EventSystem.IntraObjectHandler<RocketCarrier> OnReachedDelegate =
			new EventSystem.IntraObjectHandler<RocketCarrier>((c, data) => c.OnDestinationReached());
		private static readonly EventSystem.IntraObjectHandler<RocketCarrier> OnStateDelegate =
			new EventSystem.IntraObjectHandler<RocketCarrier>((c, data) => c.OnCraftState(data));

		public StandingExchange Terms { get { return binding?.Terms.Clone(); } }
		public long CurrentExchangeId { get { return binding != null ? binding.CurrentExchangeId : 0; } }

		protected override void OnSpawn()
		{
			base.OnSpawn();
			Subscribe((int)GameHashes.RocketLaunched, OnLaunchDelegate);
			Subscribe((int)GameHashes.ClusterDestinationReached, OnReachedDelegate);
			Subscribe((int)GameHashes.ClustercraftStateChanged, OnStateDelegate);
		}

		protected override void OnCleanUp()
		{
			Unsubscribe((int)GameHashes.RocketLaunched, OnLaunchDelegate);
			Unsubscribe((int)GameHashes.ClusterDestinationReached, OnReachedDelegate);
			Unsubscribe((int)GameHashes.ClustercraftStateChanged, OnStateDelegate);
			base.OnCleanUp();
		}

		private float Now()
		{
			return GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
		}

		private void OnLaunch()
		{
			if (binding == null)
			{
				return;
			}
			Exchange current = Exchanges.Get(binding.CurrentExchangeId);
			if (current != null && (current.State == ExchangeState.Requested || current.State == ExchangeState.InTransit))
			{
				Exchanges.SetState(current, ExchangeState.Cancelled);
			}
			ILedgerPartner partner = LogisticsNodes.Get(binding.Terms.PartnerId);
			RocketClusterDestinationSelector selector = GetComponent<RocketClusterDestinationSelector>();
			if (partner == null || selector == null || selector.GetDestination() != partner.Anchor)
			{
				return;
			}
			CraftModuleInterface cmi = GetComponent<CraftModuleInterface>();
			int pad = LogisticsEndpoints.PadId(cmi != null ? cmi.CurrentPad : null);
			Exchange x = Exchanges.Open(binding, pad, Now());
			Exchanges.SetState(x, ExchangeState.InTransit);
		}

		private void OnDestinationReached()
		{
			if (binding == null)
			{
				return;
			}
			Exchange x = Exchanges.Get(binding.CurrentExchangeId);
			if (x == null || x.State != ExchangeState.InTransit)
			{
				return;
			}
			ILedgerPartner partner = LogisticsNodes.Get(x.PartnerId);
			Clustercraft craft = GetComponent<Clustercraft>();
			if (partner == null || craft == null || craft.Location != partner.Anchor)
			{
				return;
			}
			ExchangeRequest request = new ExchangeRequest(x.Id, x.PartnerId, x.CraftId, binding.Terms.Clone());
			ExchangeResult result = partner.Commit(request, ExchangeContext.ForCraft(craft));
			Exchanges.Committed(x, result, Now());
			FrameworkLog.Info("Logistics: exchange " + x.Id + " at " + x.PartnerId + " "
				+ (result.Committed ? "EXCHANGED " + Lines(result.Exported) + " for " + Lines(result.Imported)
					: "REJECTED " + result.RejectReason));
		}

		private void OnCraftState(object data)
		{
			if (binding == null || !(data is Clustercraft.CraftStatus status) || status != Clustercraft.CraftStatus.Grounded)
			{
				return;
			}
			Exchange x = Exchanges.Get(binding.CurrentExchangeId);
			if (x == null)
			{
				return;
			}
			CraftModuleInterface cmi = GetComponent<CraftModuleInterface>();
			LaunchPad pad = cmi != null ? cmi.CurrentPad : null;
			if (x.State == ExchangeState.InTransit || x.State == ExchangeState.Requested)
			{
				Exchanges.SetState(x, ExchangeState.Cancelled);
				binding.CurrentExchangeId = 0;
			}
			else if (x.State == ExchangeState.Exchanged && pad != null && LogisticsEndpoints.IsEndpoint(pad))
			{
				x.DeliveredAt = Now();
				Exchanges.SetState(x, ExchangeState.Delivered);
				LogisticsEndpoints.NoteDelivered(pad, x.Id);
				binding.CurrentExchangeId = 0;
			}
			else if (x.State == ExchangeState.Rejected)
			{
				binding.CurrentExchangeId = 0;
			}
		}

		private static string Lines(IReadOnlyList<CargoLine> lines)
		{
			StringBuilder sb = new StringBuilder();
			foreach (CargoLine l in lines)
			{
				if (sb.Length > 0)
				{
					sb.Append(" + ");
				}
				sb.Append(l.ToString());
			}
			return sb.ToString();
		}
	}

	/// <summary>
	/// The one per-game holder of logistics state, a component on the SaveGame object (which
	/// SaveLoadRoot saves with every KMonoBehaviour on it, as it does Klei's EntombedItemManager).
	/// KSerialization sees only the byte array; the layout is ours and format-versioned [D7 A].
	/// A save loaded without this mod skips the component (SaveLoadRoot skips unknown types), so
	/// ledger stock is lost on removal but nothing else is.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public sealed class LogisticsSaveState : KMonoBehaviour, ISim1000ms
	{
		public const int FormatVersion = 1;
		private const uint Magic = 0x474F4C4F; // "OLOG" little-endian

		[Serialize]
		private byte[] blob;

		/// <summary>A blob this build could not read: kept byte for byte and written back, logistics inert.</summary>
		private byte[] unreadable;
		private bool readPending;
		private bool firstTickDone;

		public static LogisticsSaveState Instance { get; private set; }

		/// <summary>True when a newer or foreign blob was refused; logistics does nothing this game.</summary>
		public static bool Inert { get { return Instance != null && Instance.unreadable != null; } }

		private static readonly EventSystem.IntraObjectHandler<LogisticsSaveState> NewDayDelegate =
			new EventSystem.IntraObjectHandler<LogisticsSaveState>((s, data) => s.OnNewDay());

		protected override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
			LogisticsNodes.ResetForGame();
			Exchanges.ResetForGame();
			LogisticsEndpoints.ResetForGame();
		}

		[OnDeserialized]
		private void OnDeserialized()
		{
			readPending = blob != null && blob.Length > 0;
		}

		[OnSerializing]
		private void OnSerializing()
		{
			blob = unreadable ?? LogisticsBlob.Write();
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			if (readPending)
			{
				readPending = false;
				string error = LogisticsBlob.Read(blob);
				if (error != null)
				{
					unreadable = blob;
					FrameworkLog.Error("Logistics: save blob refused (" + error + "); the bytes are kept and "
						+ "logistics is inert in this game");
				}
			}
			if (GameClock.Instance != null)
			{
				GameClock.Instance.Subscribe((int)GameHashes.NewDay, NewDayDelegate);
			}
		}

		protected override void OnCleanUp()
		{
			if (GameClock.Instance != null)
			{
				GameClock.Instance.Unsubscribe((int)GameHashes.NewDay, NewDayDelegate);
			}
			if (Instance == this)
			{
				Instance = null;
			}
			base.OnCleanUp();
		}

		/// <summary>
		/// Creates every declared partner the save did not restore and whose
		/// <see cref="PartnerProfile.Applies"/> accepts this game. On the first tick, not in
		/// OnSpawn, so <c>Applies</c> can read the cluster's worlds. A saved partner is always
		/// restored, whatever <c>Applies</c> says now.
		/// </summary>
		private static void SeedDeclared()
		{
			foreach (PartnerProfile profile in LogisticsNodes.Profiles)
			{
				if (LogisticsNodes.Get(profile.Id) != null)
				{
					continue;
				}
				bool applies = true;
				if (profile.Applies != null)
				{
					try
					{
						applies = profile.Applies();
					}
					catch (Exception e)
					{
						applies = false;
						FrameworkLog.Error("Logistics: Applies threw for partner " + profile.Id + "; not created: " + e);
					}
				}
				if (!applies)
				{
					FrameworkLog.Info("Logistics: partner " + profile.Id + " does not apply to this game; not created");
					continue;
				}
				LogisticsNodes.RegisterPartner(LogisticsNodes.NewSeeded(profile));
			}
		}

		/// <summary>
		/// The first tick of a game: every vanilla cluster entity and craft has spawned, so this
		/// is where partners are placed and carriers re-attached.
		/// </summary>
		public void Sim1000ms(float dt)
		{
			if (firstTickDone || unreadable != null)
			{
				return;
			}
			firstTickDone = true;
			SeedDeclared();
			LogisticsNodes.PlaceAll();
			foreach (Clustercraft craft in Components.Clustercrafts.Items)
			{
				int id = Exchanges.CraftId(craft);
				if (Exchanges.bindings.TryGetValue(id, out Exchanges.Binding b))
				{
					Exchanges.Attach(craft, b);
				}
			}
		}

		private void OnNewDay()
		{
			if (unreadable != null)
			{
				return;
			}
			int cycle = GameClock.Instance.GetCycle();
			foreach (ILedgerPartner p in LogisticsNodes.All)
			{
				(p as LedgerPartner)?.ProduceFor(cycle);
			}
		}

		internal static void InstallPatches(Harmony harmony)
		{
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(SaveGame), "OnPrefabInit", null, PatchKind.Postfix,
				typeof(LogisticsSaveState), "SaveGameOnPrefabInitPostfix");
		}

		private static void SaveGameOnPrefabInitPostfix(SaveGame __instance)
		{
			__instance.gameObject.AddOrGet<LogisticsSaveState>();
		}

		internal static uint MagicValue { get { return Magic; } }
	}

	/// <summary>
	/// Blob v1 (little-endian): magic "OLOG", int32 version, int64 next exchange id, then
	/// partners, bindings, exchanges and endpoints, each as an int32 count and records. Strings
	/// are BinaryWriter's length-prefixed UTF-8; a disease is saved by its Db id, not its index.
	/// A layout change is a framework MINOR (old versions still read) or MAJOR (refused).
	/// </summary>
	internal static class LogisticsBlob
	{
		internal static byte[] Write()
		{
			using (MemoryStream ms = new MemoryStream())
			using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
			{
				w.Write(LogisticsSaveState.MagicValue);
				w.Write(LogisticsSaveState.FormatVersion);
				w.Write(Exchanges.nextId);

				List<LedgerPartner> ledgers = new List<LedgerPartner>();
				foreach (ILedgerPartner p in LogisticsNodes.All)
				{
					if (p is LedgerPartner lp)
					{
						ledgers.Add(lp);
					}
				}
				w.Write(ledgers.Count);
				foreach (LedgerPartner p in ledgers)
				{
					w.Write(p.Id);
					w.Write(p.DisplayName ?? p.Id);
					w.Write((byte)p.Kind);
					w.Write(p.Anchor.r);
					w.Write(p.Anchor.q);
					w.Write(p.LastProducedCycle);
					WriteLines(w, p.Inventory.Lines);
					WriteCounter(w, p.Inventory.Counters.credited);
					WriteCounter(w, p.Inventory.Counters.debited);
					WriteCounter(w, p.Inventory.Counters.produced);
				}

				w.Write(Exchanges.bindings.Count);
				foreach (Exchanges.Binding b in Exchanges.bindings.Values)
				{
					w.Write(b.CraftId);
					w.Write(b.Terms.PartnerId);
					WriteKey(w, b.Terms.PartnerReceives);
					WriteKey(w, b.Terms.PartnerGives);
					w.Write(b.Terms.LotKg);
					w.Write(b.CurrentExchangeId);
				}

				w.Write(Exchanges.all.Count);
				foreach (Exchange x in Exchanges.all.Values)
				{
					w.Write(x.Id);
					w.Write(x.PartnerId);
					w.Write(x.CraftId);
					w.Write(x.HomePadId);
					w.Write((byte)x.State);
					w.Write(x.RejectReason ?? "");
					WriteLines(w, x.Exported);
					WriteLines(w, x.Imported);
					w.Write(x.RequestedAt);
					w.Write(x.ExchangedAt);
					w.Write(x.DeliveredAt);
				}

				w.Write(LogisticsEndpoints.records.Count);
				foreach (LogisticsEndpoints.Record r in LogisticsEndpoints.records.Values)
				{
					w.Write(r.PadId);
					w.Write(r.Profile.NodeId ?? "");
					w.Write(r.LastExchangeId);
				}
				w.Flush();
				return ms.ToArray();
			}
		}

		/// <summary>Reads a blob into the (already reset) state. Returns null, or why it refused.</summary>
		internal static string Read(byte[] data)
		{
			try
			{
				using (MemoryStream ms = new MemoryStream(data))
				using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
				{
					if (r.ReadUInt32() != LogisticsSaveState.MagicValue)
					{
						return "bad magic";
					}
					int version = r.ReadInt32();
					if (version < 1 || version > LogisticsSaveState.FormatVersion)
					{
						return "format version " + version + ", this framework reads 1-" + LogisticsSaveState.FormatVersion;
					}
					long nextId = r.ReadInt64();
					List<ILedgerPartner> partners = new List<ILedgerPartner>();
					int n = r.ReadInt32();
					for (int i = 0; i < n; i++)
					{
						string id = r.ReadString();
						string name = r.ReadString();
						r.ReadByte(); // kind: only Ledger is saved in v1
						AxialI anchor = new AxialI(r.ReadInt32(), r.ReadInt32());
						int lastCycle = r.ReadInt32();
						PartnerProfile profile = LogisticsNodes.ProfileFor(id);
						LedgerPartner p = new LedgerPartner(id, profile != null ? profile.DisplayName : name, profile)
						{
							Anchor = anchor,
							LastProducedCycle = lastCycle
						};
						foreach (CargoLine line in ReadLines(r))
						{
							p.Inventory.Restore(line);
						}
						ReadCounter(r, p.Inventory.Counters.credited);
						ReadCounter(r, p.Inventory.Counters.debited);
						ReadCounter(r, p.Inventory.Counters.produced);
						if (profile == null)
						{
							FrameworkLog.Warn("Logistics: saved partner " + id + " has no declared profile; kept inert, "
								+ "its stock is not deleted");
						}
						partners.Add(p);
					}
					List<Exchanges.Binding> bindings = new List<Exchanges.Binding>();
					n = r.ReadInt32();
					for (int i = 0; i < n; i++)
					{
						Exchanges.Binding b = new Exchanges.Binding { CraftId = r.ReadInt32() };
						b.Terms = new StandingExchange
						{
							PartnerId = r.ReadString(),
							PartnerReceives = ReadKey(r),
							PartnerGives = ReadKey(r),
							LotKg = r.ReadSingle()
						};
						b.CurrentExchangeId = r.ReadInt64();
						bindings.Add(b);
					}
					List<Exchange> exchanges = new List<Exchange>();
					n = r.ReadInt32();
					for (int i = 0; i < n; i++)
					{
						Exchange x = new Exchange
						{
							Id = r.ReadInt64(),
							PartnerId = r.ReadString(),
							CraftId = r.ReadInt32(),
							HomePadId = r.ReadInt32(),
							State = (ExchangeState)r.ReadByte()
						};
						string reason = r.ReadString();
						x.RejectReason = reason.Length > 0 ? reason : null;
						x.Exported = ReadLines(r);
						x.Imported = ReadLines(r);
						x.RequestedAt = r.ReadSingle();
						x.ExchangedAt = r.ReadSingle();
						x.DeliveredAt = r.ReadSingle();
						exchanges.Add(x);
					}
					List<LogisticsEndpoints.Record> endpoints = new List<LogisticsEndpoints.Record>();
					n = r.ReadInt32();
					for (int i = 0; i < n; i++)
					{
						endpoints.Add(new LogisticsEndpoints.Record
						{
							PadId = r.ReadInt32(),
							Profile = new EndpointProfile { NodeId = r.ReadString() },
							LastExchangeId = r.ReadInt64()
						});
					}

					// Everything parsed: only now touch the live state, so a truncated blob
					// leaves the game with nothing half-loaded.
					Exchanges.nextId = Math.Max(1, nextId);
					foreach (ILedgerPartner p in partners)
					{
						LogisticsNodes.RegisterPartner(p);
					}
					foreach (Exchanges.Binding b in bindings)
					{
						Exchanges.bindings[b.CraftId] = b;
					}
					foreach (Exchange x in exchanges)
					{
						Exchanges.all[x.Id] = x;
					}
					foreach (LogisticsEndpoints.Record e in endpoints)
					{
						LogisticsEndpoints.records[e.PadId] = e;
					}
					return null;
				}
			}
			catch (EndOfStreamException)
			{
				return "truncated";
			}
			catch (Exception e)
			{
				return e.GetType().Name + ": " + e.Message;
			}
		}

		private static void WriteKey(BinaryWriter w, CargoKey key)
		{
			w.Write(key.Id.Name ?? "");
			w.Write(key.IsElement);
		}

		private static CargoKey ReadKey(BinaryReader r)
		{
			string name = r.ReadString();
			bool isElement = r.ReadBoolean();
			return new CargoKey(TagManager.Create(name), isElement);
		}

		private static void WriteLines(BinaryWriter w, IReadOnlyList<CargoLine> lines)
		{
			w.Write(lines.Count);
			foreach (CargoLine l in lines)
			{
				WriteKey(w, l.Key);
				w.Write(l.Kg);
				w.Write(l.TemperatureK);
				string disease = "";
				if (l.DiseaseIdx != byte.MaxValue && l.DiseaseIdx < Db.Get().Diseases.Count)
				{
					disease = Db.Get().Diseases[l.DiseaseIdx].Id;
				}
				w.Write(disease);
				w.Write(l.DiseaseCount);
			}
		}

		private static CargoLine[] ReadLines(BinaryReader r)
		{
			int n = r.ReadInt32();
			CargoLine[] lines = new CargoLine[n];
			for (int i = 0; i < n; i++)
			{
				CargoKey key = ReadKey(r);
				float kg = r.ReadSingle();
				float t = r.ReadSingle();
				string disease = r.ReadString();
				int count = r.ReadInt32();
				byte idx = disease.Length > 0 ? Db.Get().Diseases.GetIndex(new HashedString(disease)) : byte.MaxValue;
				lines[i] = new CargoLine(key, kg, t, idx, count);
			}
			return lines;
		}

		private static void WriteCounter(BinaryWriter w, Dictionary<CargoKey, float> d)
		{
			List<CargoKey> keys = new List<CargoKey>(d.Keys);
			keys.Sort((a, b) => string.CompareOrdinal(a.Id.Name, b.Id.Name));
			w.Write(keys.Count);
			foreach (CargoKey k in keys)
			{
				WriteKey(w, k);
				w.Write(d[k]);
			}
		}

		private static void ReadCounter(BinaryReader r, Dictionary<CargoKey, float> d)
		{
			int n = r.ReadInt32();
			for (int i = 0; i < n; i++)
			{
				CargoKey k = ReadKey(r);
				d[k] = r.ReadSingle();
			}
		}
	}

	/// <summary>
	/// Entry point. OniFramework patches nothing by being loaded, so a consumer calls
	/// <see cref="Install"/> from its <c>UserMod2.OnLoad</c>: it adds the per-game
	/// <see cref="LogisticsSaveState"/> to the SaveGame object. Idempotent.
	/// </summary>
	public static class LogisticsSystem
	{
		private static bool installed;

		public static void Install(Harmony harmony)
		{
			if (harmony == null)
			{
				throw new ArgumentNullException("harmony");
			}
			if (installed)
			{
				return;
			}
			LogisticsSaveState.InstallPatches(harmony);
			installed = true;
		}
	}
}
