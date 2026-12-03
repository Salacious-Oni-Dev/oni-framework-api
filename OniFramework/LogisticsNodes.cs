using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace OniFramework.Logistics
{
	/// <summary>Explicit values: saved in the logistics blob.</summary>
	public enum PartnerKind : byte
	{
		/// <summary>A counted stock at a cluster hex (the slice's only kind).</summary>
		Ledger = 1,

		/// <summary>RESERVED (R2): another colony in the same lockstep game. Not built in Alpha 3.</summary>
		Colony = 2,

		/// <summary>RESERVED (R3): an expiring ledger node. Not built in Alpha 3.</summary>
		Contact = 3
	}

	/// <summary>
	/// Something a rocket can trade with (the D11 seam). <see cref="Commit"/> is sim-thread only,
	/// called from a sim callback, and reads only saved state (see <see cref="Exchanges"/>).
	/// A partner registered through <see cref="LogisticsNodes.RegisterPartner"/> that is not a
	/// <see cref="LedgerPartner"/> saves its own state; the framework saves only its id.
	/// </summary>
	public interface ILedgerPartner
	{
		/// <summary>Stable, saved, unique per game.</summary>
		string Id { get; }
		string DisplayName { get; }
		PartnerKind Kind { get; }

		/// <summary>The hex an exchange happens at; <c>AxialI.INVALID</c> until placed.</summary>
		AxialI Anchor { get; }
		BarterTable Barter { get; }
		IPricePolicy Pricing { get; }
		float Available(CargoKey key);
		ExchangeResult Commit(ExchangeRequest request, ExchangeContext context);
	}

	/// <summary>
	/// The code half of a ledger partner: re-declared on every load (the PlanetaryEnvironment
	/// pattern). Its state (anchor, stock, counters) comes from the save and is matched by
	/// <see cref="Id"/>.
	/// </summary>
	public sealed class PartnerProfile
	{
		public string Id;
		public string DisplayName;

		/// <summary>Placement rings, clipped to the cluster's own [1, numRings - 1] [D1 A].</summary>
		public int MinRing = 3;
		public int MaxRing = 7;

		/// <summary>A vanilla cluster-map anim and its initial anim; no new kanim [D1 A].</summary>
		public string MapAnimFile = "harvestable_space_poi_kanim";
		public string MapInitialAnim = "cloud";

		/// <summary>The stock a new game starts the partner with [D3 A].</summary>
		public List<CargoLine> SeedStock = new List<CargoLine>();

		/// <summary>Credited once per cycle, at the new day, and counted as produced [D3 A].</summary>
		public List<CargoLine> ProductionPerCycle = new List<CargoLine>();
		public BarterTable Barter;

		/// <summary>
		/// Whether this game gets the partner. Asked once, on the first sim tick of a game whose
		/// save holds no state for it, when the cluster's worlds exist; null means every game. A
		/// false answer creates nothing; a partner already in the save is restored regardless.
		/// </summary>
		public Func<bool> Applies;
	}

	/// <summary>
	/// A partner whose stock is a <see cref="LedgerInventory"/> at a cluster hex. It is placed
	/// once per game, deterministically from the game seed, and its hex is revealed [D9 A].
	/// </summary>
	public sealed class LedgerPartner : ILedgerPartner
	{
		public string Id { get; }
		public string DisplayName { get; }
		public PartnerKind Kind { get { return PartnerKind.Ledger; } }
		public AxialI Anchor { get; internal set; } = AxialI.INVALID;
		public BarterTable Barter { get { return Profile?.Barter; } }
		public IPricePolicy Pricing { get; set; } = BarterPricePolicy.Instance;
		public LedgerInventory Inventory { get; } = new LedgerInventory();

		/// <summary>Null when a saved partner's profile was not declared this load: kept, inert, logged.</summary>
		public PartnerProfile Profile { get; internal set; }

		/// <summary>The last cycle whose production was credited (saved).</summary>
		public int LastProducedCycle { get; internal set; } = -1;

		internal GameObject mapEntity;

		internal LedgerPartner(string id, string displayName, PartnerProfile profile)
		{
			Id = id;
			DisplayName = displayName;
			Profile = profile;
		}

		public float Available(CargoKey key)
		{
			return Inventory.Available(key);
		}

		public ExchangeResult Commit(ExchangeRequest request, ExchangeContext context)
		{
			if (Profile == null)
			{
				return ExchangeResult.Reject(RejectCodes.NoPartner);
			}
			Quote quote = Pricing.Quote(this, request, context);
			if (!quote.Accepted)
			{
				return ExchangeResult.Reject(quote.RejectReason);
			}
			BarterRow row = quote.Row;
			// Remove from the bays first. Nothing has touched the ledger yet, so a short removal
			// only has to put back what it took.
			List<ExchangeContext.Taken> taken = context.TakeFromBays(row.PartnerReceives, quote.ReceiveKg);
			float takenKg = ExchangeContext.TotalKg(taken);
			if (Math.Abs(takenKg - quote.ReceiveKg) > Math.Max(1e-3f, quote.ReceiveKg * 1e-5f))
			{
				context.PutBack(taken);
				return ExchangeResult.Reject(RejectCodes.TransferFailed);
			}
			CargoLine exported = ExchangeContext.Aggregate(row.PartnerReceives, taken);
			if (!Inventory.CanDebit(row.PartnerGives, quote.GiveKg))
			{
				context.PutBack(taken);
				return ExchangeResult.Reject(RejectCodes.ShortStock);
			}
			Inventory.Credit(exported);
			CargoLine imported = Inventory.Debit(row.PartnerGives, quote.GiveKg);
			float placed = context.AddToBays(imported);
			if (Math.Abs(placed - imported.Kg) > Math.Max(1e-3f, imported.Kg * 1e-5f))
			{
				// Undo in reverse: whatever reached the bays comes back out to the ledger, the
				// ledger hands back the export, and the export returns to its bays. The
				// counters record both directions, so the books still close.
				List<ExchangeContext.Taken> back = context.TakeFromBays(row.PartnerGives, placed);
				CargoLine returned = ExchangeContext.Aggregate(row.PartnerGives, back);
				Inventory.Credit(new CargoLine(imported.Key, returned.Kg + (imported.Kg - placed),
					imported.TemperatureK, imported.DiseaseIdx, imported.DiseaseCount));
				Inventory.Debit(row.PartnerReceives, exported.Kg);
				context.PutBack(taken);
				return ExchangeResult.Reject(RejectCodes.TransferFailed);
			}
			return ExchangeResult.Commit(new[] { exported }, new[] { imported });
		}

		internal void ProduceFor(int cycle)
		{
			if (Profile == null || cycle <= LastProducedCycle)
			{
				return;
			}
			foreach (CargoLine line in Profile.ProductionPerCycle)
			{
				Inventory.Produce(line);
			}
			LastProducedCycle = cycle;
		}
	}

	/// <summary>
	/// The registry of partners in the current game. Mutating members are sim-thread only.
	/// Profiles declared with <see cref="DeclareProfile"/> outlive a game; partners do not.
	/// </summary>
	public static class LogisticsNodes
	{
		private static readonly List<PartnerProfile> profiles = new List<PartnerProfile>();
		private static readonly List<ILedgerPartner> partners = new List<ILedgerPartner>();

		public static IReadOnlyList<ILedgerPartner> All { get { return partners; } }
		public static IReadOnlyList<PartnerProfile> Profiles { get { return profiles; } }

		public static event Action<ILedgerPartner> PartnerRegistered;

		/// <summary>
		/// Declares a ledger partner for every game its <see cref="PartnerProfile.Applies"/> accepts. Call it from <c>UserMod2.OnLoad</c>;
		/// each game then gets one <see cref="LedgerPartner"/> per profile, restored from the
		/// save when it has one and seeded and placed on the first sim tick when it does not.
		/// Returns false on a duplicate id.
		/// </summary>
		public static bool DeclareProfile(PartnerProfile profile)
		{
			Validate(profile);
			foreach (PartnerProfile p in profiles)
			{
				if (p.Id == profile.Id)
				{
					return false;
				}
			}
			profiles.Add(profile);
			return true;
		}

		/// <summary>Registers a partner in the running game. False on a duplicate id.</summary>
		public static bool RegisterPartner(ILedgerPartner partner)
		{
			if (partner == null)
			{
				throw new ArgumentNullException("partner");
			}
			if (Get(partner.Id) != null)
			{
				return false;
			}
			partners.Add(partner);
			PartnerRegistered?.Invoke(partner);
			return true;
		}

		/// <summary>
		/// Creates a ledger partner in the running game from a profile that was not declared at
		/// load: seeds it, places it (once the cluster grid exists), registers it and returns it.
		/// Returns the existing partner when one with the profile's id is already registered.
		/// </summary>
		public static LedgerPartner CreateLedgerPartner(PartnerProfile profile)
		{
			Validate(profile);
			if (Get(profile.Id) is LedgerPartner existing)
			{
				return existing;
			}
			LedgerPartner partner = NewSeeded(profile);
			RegisterPartner(partner);
			if (ClusterGrid.Instance != null)
			{
				Place(partner);
			}
			return partner;
		}

		public static ILedgerPartner Get(string id)
		{
			foreach (ILedgerPartner p in partners)
			{
				if (p.Id == id)
				{
					return p;
				}
			}
			return null;
		}

		public static ILedgerPartner AtLocation(AxialI hex)
		{
			foreach (ILedgerPartner p in partners)
			{
				if (p.Anchor == hex)
				{
					return p;
				}
			}
			return null;
		}

		internal static PartnerProfile ProfileFor(string id)
		{
			foreach (PartnerProfile p in profiles)
			{
				if (p.Id == id)
				{
					return p;
				}
			}
			return null;
		}

		internal static LedgerPartner NewSeeded(PartnerProfile profile)
		{
			LedgerPartner partner = new LedgerPartner(profile.Id, profile.DisplayName, profile);
			foreach (CargoLine line in profile.SeedStock)
			{
				partner.Inventory.Restore(line);
			}
			partner.LastProducedCycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() : 0;
			return partner;
		}

		internal static void ResetForGame()
		{
			foreach (ILedgerPartner p in partners)
			{
				if (p is LedgerPartner lp && lp.mapEntity != null)
				{
					UnityEngine.Object.Destroy(lp.mapEntity);
					lp.mapEntity = null;
				}
			}
			partners.Clear();
		}

		/// <summary>
		/// Places every unplaced ledger partner and spawns every missing map entity. Runs on the
		/// first sim tick of a game, when every vanilla cluster entity has registered.
		/// </summary>
		internal static void PlaceAll()
		{
			foreach (ILedgerPartner p in partners)
			{
				if (p is LedgerPartner lp && lp.Profile != null)
				{
					Place(lp);
				}
			}
		}

		internal static void Place(LedgerPartner partner)
		{
			ClusterGrid grid = ClusterGrid.Instance;
			if (grid == null)
			{
				return;
			}
			if (partner.Anchor == AxialI.INVALID)
			{
				AxialI hex = PickHex(grid, partner.Profile, partner.Id);
				if (hex == AxialI.INVALID)
				{
					FrameworkLog.Error("Logistics: no free hex in rings " + partner.Profile.MinRing + "-"
						+ partner.Profile.MaxRing + " for partner " + partner.Id + "; it stays unplaced");
					return;
				}
				partner.Anchor = hex;
				FrameworkLog.Info("Logistics: partner " + partner.Id + " placed at (" + hex.r + "," + hex.q
					+ "), ring " + grid.GetCellRing(hex));
			}
			if (partner.mapEntity == null)
			{
				partner.mapEntity = LogisticsPartnerEntity.Spawn(partner);
			}
			ClusterFogOfWarManager.Instance fog = SaveGame.Instance != null
				? SaveGame.Instance.GetSMI<ClusterFogOfWarManager.Instance>() : null;
			fog?.RevealLocation(partner.Anchor);
		}

		/// <summary>
		/// The deterministic hex: every valid, empty hex in the profile's rings, in
		/// <c>AxialUtil.GetRings</c> order, indexed by an FNV-1a hash of the game seed and the
		/// partner id. No UnityEngine.Random, so every lockstep peer picks the same hex.
		/// </summary>
		internal static AxialI PickHex(ClusterGrid grid, PartnerProfile profile, string id)
		{
			int min = Math.Max(1, profile.MinRing);
			int max = Math.Min(grid.numRings - 1, profile.MaxRing);
			if (max < min)
			{
				return AxialI.INVALID;
			}
			List<AxialI> free = new List<AxialI>();
			foreach (AxialI hex in AxialUtil.GetRings(AxialI.ZERO, min, max))
			{
				if (!grid.IsValidCell(hex))
				{
					continue;
				}
				if (grid.cellContents.TryGetValue(hex, out List<ClusterGridEntity> here) && here.Count > 0)
				{
					continue;
				}
				if (AtLocation(hex) != null)
				{
					continue;
				}
				free.Add(hex);
			}
			if (free.Count == 0)
			{
				return AxialI.INVALID;
			}
			int seed = SaveLoader.Instance != null && SaveLoader.Instance.clusterDetailSave != null
				? SaveLoader.Instance.clusterDetailSave.globalWorldSeed : 0;
			uint h = 2166136261u;
			foreach (byte b in BitConverter.GetBytes(seed))
			{
				h = (h ^ b) * 16777619u;
			}
			foreach (byte b in Encoding.UTF8.GetBytes(id))
			{
				h = (h ^ b) * 16777619u;
			}
			return free[(int)(h % (uint)free.Count)];
		}

		private static void Validate(PartnerProfile profile)
		{
			if (profile == null)
			{
				throw new ArgumentNullException("profile");
			}
			if (string.IsNullOrEmpty(profile.Id))
			{
				throw new ArgumentException("PartnerProfile.Id is required");
			}
			if (profile.Barter == null)
			{
				throw new ArgumentException("PartnerProfile " + profile.Id + " has no Barter table");
			}
		}
	}

	/// <summary>
	/// The partner's mark on the cluster map: a POI-layer entity in a vanilla anim, with a status
	/// item that lists its stock [D8 A]. It is NOT saved (no SaveLoadRoot); the logistics blob
	/// holds the anchor and the entity is spawned again on every load, so removing the mod leaves
	/// no orphan in the save.
	/// </summary>
	public sealed class LogisticsPartnerEntity : ClusterGridEntity
	{
		public string partnerId;
		public string displayName;
		public string animFile;
		public string initialAnim;

		private static StatusItem stockStatus;

		public override string Name { get { return displayName; } }
		public override EntityLayer Layer { get { return EntityLayer.POI; } }
		public override bool IsVisible { get { return true; } }
		public override ClusterRevealLevel IsVisibleInFOW { get { return ClusterRevealLevel.Visible; } }

		public override List<ClusterGridEntity.AnimConfig> AnimConfigs
		{
			get
			{
				return new List<ClusterGridEntity.AnimConfig>
				{
					new ClusterGridEntity.AnimConfig
					{
						animFile = Assets.GetAnim(animFile),
						initialAnim = initialAnim
					}
				};
			}
		}

		public override Sprite GetUISprite()
		{
			Sprite s = Def.GetUISpriteFromMultiObjectAnim(AnimConfigs[0].animFile, AnimConfigs[0].initialAnim);
			return s != null ? s : base.GetUISprite();
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			KSelectable selectable = GetComponent<KSelectable>();
			if (selectable != null)
			{
				selectable.AddStatusItem(StockStatus(), this);
			}
		}

		internal static GameObject Spawn(LedgerPartner partner)
		{
			GameObject prefab = Assets.GetPrefab(LogisticsPartnerEntityConfig.ID);
			if (prefab == null)
			{
				FrameworkLog.Error("Logistics: prefab " + LogisticsPartnerEntityConfig.ID
					+ " is not registered; partner " + partner.Id + " has no map entity");
				return null;
			}
			GameObject go = Util.KInstantiate(prefab, Vector3.zero);
			LogisticsPartnerEntity e = go.GetComponent<LogisticsPartnerEntity>();
			e.partnerId = partner.Id;
			e.displayName = partner.DisplayName;
			e.animFile = partner.Profile.MapAnimFile;
			e.initialAnim = partner.Profile.MapInitialAnim;
			e.m_location = partner.Anchor;
			go.SetActive(true);
			return go;
		}

		private static StatusItem StockStatus()
		{
			if (stockStatus == null)
			{
				Strings.Add("STRINGS.MISC.STATUSITEMS.ONILOGISTICSSTOCK.NAME", "Trade partner: {Stock}");
				Strings.Add("STRINGS.MISC.STATUSITEMS.ONILOGISTICSSTOCK.TOOLTIP", "Barter rows:\n{Rows}");
				stockStatus = new StatusItem("OniLogisticsStock", "MISC", "", StatusItem.IconType.Info,
					NotificationType.Neutral, false, OverlayModes.None.ID);
				stockStatus.resolveStringCallback = (str, data) =>
					str.Replace("{Stock}", StockText(data as LogisticsPartnerEntity));
				stockStatus.resolveTooltipCallback = (str, data) =>
					str.Replace("{Rows}", RowsText(data as LogisticsPartnerEntity));
			}
			return stockStatus;
		}

		private static string StockText(LogisticsPartnerEntity e)
		{
			if (!(LogisticsNodes.Get(e?.partnerId) is LedgerPartner p) || p.Inventory.Lines.Count == 0)
			{
				return "no stock";
			}
			StringBuilder sb = new StringBuilder();
			foreach (CargoLine line in p.Inventory.Lines)
			{
				if (sb.Length > 0)
				{
					sb.Append(", ");
				}
				sb.Append(GameUtil.GetFormattedMass(line.Kg)).Append(' ').Append(line.Key.Id.ProperNameStripLink());
			}
			return sb.ToString();
		}

		private static string RowsText(LogisticsPartnerEntity e)
		{
			ILedgerPartner p = LogisticsNodes.Get(e?.partnerId);
			if (p?.Barter == null)
			{
				return "none";
			}
			StringBuilder sb = new StringBuilder();
			foreach (BarterRow row in p.Barter.Rows)
			{
				if (ExchangeContext.IsDuplicant(row.PartnerGives) && !ExchangeContext.DuplicantsOffered)
				{
					continue;
				}
				sb.Append("  ").Append(row.PartnerReceives.Id.ProperNameStripLink()).Append(" in, ")
					.Append(row.Ratio.ToString("0.###")).Append(" kg ")
					.Append(row.PartnerGives.Id.ProperNameStripLink()).Append(" out per kg\n");
			}
			return sb.ToString();
		}
	}

	/// <summary>
	/// Registers the partner map-entity prefab. Found by ONI's own entity scan, so the framework
	/// patches nothing for it. Spaced Out only: the cluster map is.
	/// </summary>
	public sealed class LogisticsPartnerEntityConfig : IEntityConfig, IHasDlcRestrictions
	{
		public const string ID = "OniLogisticsPartner";

		public string[] GetRequiredDlcIds()
		{
			return new[] { DlcManager.EXPANSION1_ID };
		}

		public string[] GetForbiddenDlcIds()
		{
			return null;
		}

		// net48 has no default interface methods, so the two members Klei gives defaults have to be
		// written out. Null means "no restriction from this member": EntityConfigManager then reads
		// the required/forbidden lists above.
		public string[] GetAnyRequiredDlcIds()
		{
			return null;
		}

		public string[] GetDlcIds()
		{
			return null;
		}

		public GameObject CreatePrefab()
		{
			GameObject go = EntityTemplates.CreateEntity(ID, "Trade partner");
			go.AddOrGet<LogisticsPartnerEntity>();
			go.AddOrGet<InfoDescription>().description =
				"A trading post that barters at fixed rates. Its stock is counted: it only gives what it holds.";
			return go;
		}

		public void OnPrefabInit(GameObject inst)
		{
		}

		public void OnSpawn(GameObject inst)
		{
		}
	}

	/// <summary>What an endpoint is for. <see cref="WeatherGate"/> is RESERVED (R11): always null.</summary>
	public sealed class EndpointProfile
	{
		public string NodeId;
		public object WeatherGate;
	}

	public readonly struct EndpointState
	{
		public bool Occupied { get; }
		public int InboundCraftId { get; }
		public long LastExchangeId { get; }

		public EndpointState(bool occupied, int inboundCraftId, long lastExchangeId)
		{
			Occupied = occupied;
			InboundCraftId = inboundCraftId;
			LastExchangeId = lastExchangeId;
		}
	}

	/// <summary>
	/// Marks launch pads as home: an exchange is Delivered when its craft is Grounded at a
	/// registered endpoint. Unloading stays vanilla (LaunchPadMaterialDistributor); there are no
	/// acceptance rules (R13). Keyed by the pad's KPrefabID.InstanceID, which is saved.
	/// </summary>
	public static class LogisticsEndpoints
	{
		internal sealed class Record
		{
			public int PadId;
			public EndpointProfile Profile;
			public long LastExchangeId;
		}

		internal static readonly Dictionary<int, Record> records = new Dictionary<int, Record>();

		public static event Action<LaunchPad, EndpointState> EndpointStateChanged;

		public static bool Register(LaunchPad pad, EndpointProfile profile)
		{
			int id = PadId(pad);
			if (id == KPrefabID.InvalidInstanceID || records.ContainsKey(id))
			{
				return false;
			}
			records[id] = new Record { PadId = id, Profile = profile ?? new EndpointProfile() };
			return true;
		}

		public static bool IsEndpoint(LaunchPad pad)
		{
			return records.ContainsKey(PadId(pad));
		}

		public static EndpointState Get(LaunchPad pad)
		{
			if (!records.TryGetValue(PadId(pad), out Record r))
			{
				return default(EndpointState);
			}
			int inbound = KPrefabID.InvalidInstanceID;
			foreach (Exchange x in Exchanges.all.Values)
			{
				if (x.State == ExchangeState.Exchanged || x.State == ExchangeState.InTransit)
				{
					if (x.HomePadId == r.PadId)
					{
						inbound = x.CraftId;
					}
				}
			}
			return new EndpointState(pad.LandedRocket != null, inbound, r.LastExchangeId);
		}

		internal static int PadId(LaunchPad pad)
		{
			KPrefabID id = pad != null ? pad.GetComponent<KPrefabID>() : null;
			return id != null ? id.InstanceID : KPrefabID.InvalidInstanceID;
		}

		internal static void NoteDelivered(LaunchPad pad, long exchangeId)
		{
			if (records.TryGetValue(PadId(pad), out Record r))
			{
				r.LastExchangeId = exchangeId;
				EndpointStateChanged?.Invoke(pad, Get(pad));
			}
		}

		internal static void ResetForGame()
		{
			records.Clear();
		}
	}
}
