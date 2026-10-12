using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// One fuel's row in <see cref="Combustion"/>: what a kilogram of it is made of and how much
	/// heat burning it completely releases. Everything else -- the oxygen it needs, what it turns
	/// into, how much soot a starved burn leaves -- is DERIVED from these numbers, so a row cannot
	/// describe a burn that creates or destroys matter.
	///
	/// The composition is an ultimate analysis by mass: carbon, hydrogen, oxygen, and everything
	/// else as <see cref="Ash"/>. Minor elements (nitrogen, sulphur) are folded into the ash by the
	/// row's author; the four fractions must sum to 1 within 0.01, and are normalised to exactly 1.
	/// </summary>
	public sealed class CombustionFuel
	{
		/// <summary>The element that burns.</summary>
		public readonly SimHashes Fuel;

		/// <summary>Mass fraction of carbon.</summary>
		public readonly float Carbon;

		/// <summary>Mass fraction of hydrogen.</summary>
		public readonly float Hydrogen;

		/// <summary>Mass fraction of oxygen already bound in the fuel.</summary>
		public readonly float Oxygen;

		/// <summary>Mass fraction that does not burn. Leaves as the ash particulate lane.</summary>
		public readonly float Ash;

		/// <summary>
		/// Lower heating value of a COMPLETE burn, J per kg of fuel, with the water leaving as
		/// vapour. A real number from the literature; <see cref="Combustion.EnergyScale"/> is where
		/// the game scales it.
		/// </summary>
		public readonly float HeatingValueJPerKg;

		/// <summary>
		/// Share of the fuel's carbon that becomes soot even with all the oxygen it wants -- a
		/// clean fire is not perfectly clean. 0 to 1.
		/// </summary>
		public readonly float CleanSootFraction;

		/// <summary>
		/// The element the fuel's hydrogen leaves as, oxidised. Steam for a physical row; a row may
		/// name another gas to follow Stationeers' product species (its methane burns to Pollutant
		/// and CO2, with no water). Mass is the same either way: nine times the hydrogen.
		/// </summary>
		public readonly SimHashes HydrogenProduct;

		/// <summary>Where the numbers come from, for the reader of a row; not interpreted.</summary>
		public readonly string Source;

		public CombustionFuel(SimHashes fuel, float carbon, float hydrogen, float oxygen, float ash,
			float heatingValueJPerKg, float cleanSootFraction = 0f,
			SimHashes hydrogenProduct = SimHashes.Steam, string source = null)
		{
			if (!(carbon >= 0f) || !(hydrogen >= 0f) || !(oxygen >= 0f) || !(ash >= 0f))
			{
				throw new ArgumentException("composition fractions must be finite and >= 0");
			}
			float sum = carbon + hydrogen + oxygen + ash;
			if (Mathf.Abs(sum - 1f) > 0.01f)
			{
				throw new ArgumentException("composition of " + fuel + " sums to " + sum
					+ ", not 1 (fold minor elements into ash)");
			}
			if (!(heatingValueJPerKg >= 0f) || float.IsInfinity(heatingValueJPerKg))
			{
				throw new ArgumentException("heating value must be finite and >= 0");
			}
			Fuel = fuel;
			Carbon = carbon / sum;
			Hydrogen = hydrogen / sum;
			Oxygen = oxygen / sum;
			Ash = ash / sum;
			HeatingValueJPerKg = heatingValueJPerKg;
			CleanSootFraction = Mathf.Clamp01(cleanSootFraction);
			HydrogenProduct = hydrogenProduct;
			Source = source;
		}
	}

	/// <summary>One product of a burn, in kg.</summary>
	public struct CombustionProduct
	{
		public SimHashes Element;
		public float Kg;

		public CombustionProduct(SimHashes element, float kg)
		{
			Element = element;
			Kg = kg;
		}
	}

	/// <summary>
	/// What a burn did. Mass closes exactly: <c>FuelKg + OxygenUsedKg</c> equals the products
	/// plus <see cref="SootKg"/> plus <see cref="AshKg"/>, to float rounding.
	/// </summary>
	public struct BurnResult
	{
		/// <summary>True when the fuel had no row, or the burn got too little oxygen to stay lit
		/// (<see cref="Combustion.MinOxygenRatio"/>). Then nothing burned and nothing was used.</summary>
		public bool Extinguished;

		/// <summary>Fuel burned, kg.</summary>
		public float FuelKg;

		/// <summary>Free oxygen the burn used, kg. Never more than it was offered.</summary>
		public float OxygenUsedKg;

		/// <summary>Free oxygen the burn wanted for a complete burn of <see cref="FuelKg"/>.</summary>
		public float OxygenNeededKg;

		/// <summary>The gases it made: carbon dioxide, the hydrogen product, and any surplus fuel
		/// oxygen. Zero-mass entries are left out.</summary>
		public CombustionProduct[] Products;

		/// <summary>Carbon that did not burn, for the soot particulate lane.</summary>
		public float SootKg;

		/// <summary>The fuel's ash, for the ash particulate lane.</summary>
		public float AshKg;

		/// <summary>Share of the burnable carbon that reached CO2: 1 is a clean burn.</summary>
		public float CleanBurn;

		/// <summary>Heat released, J, AFTER <see cref="Combustion.EnergyScale"/>. Unburned carbon
		/// keeps its share of the heating value.</summary>
		public double HeatJ;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only: the temperature the gas products were placed at,
		/// K, from the heat released plus the sensible heat of what went in. 0 for a pure
		/// <see cref="Combustion.Burn"/>.
		/// </summary>
		public float ProductTemperatureK;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only, when the products were entrained
		/// (<see cref="EntrainedCells"/> above 0): the temperature the receiving gas lands at, K --
		/// its heat-capacity-weighted mean before the burn plus the one rise every entrained cell
		/// takes. What the air beside the fire reads, where <see cref="ProductTemperatureK"/> is the
		/// flame's. 0 when the products were placed whole (no entrainment).
		/// </summary>
		public float MixTemperatureK;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only: the temperature of the oxygen the burn drew, K --
		/// the sim's own mass-weighted temperature over the cells the draw took from, as its
		/// consume callback reported it. The burn's books use it for the oxygen's sensible heat
		/// (OxygenUsedKg x c x this), and the unused oxygen goes back at it. A caller cannot read
		/// it from the grid afterwards: the draw has changed those cells by the time the burn
		/// completes. 0 when no oxygen arrived.
		/// </summary>
		public float OxygenTemperatureK;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only: how many cells the products were shared over
		/// (<see cref="Combustion.EntrainDepth"/>). 0 when they were placed whole, one product to a
		/// cell, as earlier framework versions always did.
		/// </summary>
		public int EntrainedCells;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only: heat the products could not carry because their
		/// temperature would have passed the sim's ceiling (<c>Sim.MaxTemperature</c>), J.
		/// Normally 0; a burn that reports more is losing energy and says so, rather than letting
		/// the sim clamp it silently.
		/// </summary>
		public double ClampedHeatJ;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only: the burn's own cell held at least
		/// <see cref="Combustion.DrownKg"/> of liquid, when it was asked for or when its oxygen came
		/// back, so it went out (<see cref="Extinguished"/> is true too). No oxygen was used; a caller
		/// gets its fuel back as for any burn that went out.
		/// </summary>
		public bool Drowned;

		/// <summary>
		/// <see cref="Combustion.BurnAt"/> only: liquid in the burn's own cell (under
		/// <see cref="Combustion.DrownKg"/>) that the burn's heat was spent boiling, kg, as planned
		/// when the burn completed. The sim's own count of what it then gave up is
		/// <see cref="Combustion.BoiledKg"/>.
		/// </summary>
		public float BoiledKg;
	}

	/// <summary>
	/// BURNING THINGS THE SAME WAY EVERYWHERE.
	/// (The smoke system came from an idea by Kaz.)
	///
	/// A table of fuels (<see cref="CombustionFuel"/>, registered by a gameplay mod -- Mod 2 ships
	/// the first rows) and two ways to burn them:
	/// <list type="bullet">
	/// <item><see cref="Burn"/> -- arithmetic only. Given fuel and the oxygen on offer, it returns
	/// the oxygen used, the gases made, the soot and ash, and the heat. Touches nothing.</item>
	/// <item><see cref="BurnAt"/> -- does it in the world: draws the oxygen out of the cells around
	/// a point, puts the gases back hot, and puts the soot and ash into the air as
	/// <see cref="Particulate"/>.</item>
	/// </list>
	///
	/// <b>THE SHAPE IS STATIONEERS'</b> (<c>Combustion.CombustionResult</c>: a fuel, an oxidiser
	/// ratio, a product list, heat out), with three differences from it. Rows are per KILOGRAM and derived from composition, because Stationeers counts
	/// moles in a way that creates mass and every rig here closes a kg ledger. Heat is a real
	/// heating value times one <see cref="EnergyScale"/>, not a per-mole game number. And a fire
	/// short of oxygen leaves its unburned carbon as SOOT -- Stationeers computes a clean-burn
	/// ratio but only colours the flame with it.
	///
	/// <b>A STARVED BURN.</b> The fuel's own oxygen goes to its hydrogen first; free oxygen covers
	/// the rest of the hydrogen and then the carbon. Carbon that finds no oxygen is soot. Offered
	/// less than <see cref="MinOxygenRatio"/> of what it needs, or not enough to burn its hydrogen,
	/// the fire is out: nothing burns, nothing is used.
	///
	/// Oxygen is the only oxidiser: ONI has no nitrous oxide or ozone. Nothing here ignites on its
	/// own -- a burn happens where code calls it; world fires are a later slice.
	/// </summary>
	public static class Combustion
	{
		/// <summary>Heating value of carbon burned to CO2, J/kg (393.5 kJ/mol over 12.011 g/mol).
		/// What a kilogram of soot that did not burn takes away from a burn's heat.</summary>
		public const float CarbonHeatingValueJPerKg = 32.76e6f;

		private static readonly Dictionary<SimHashes, CombustionFuel> fuels =
			new Dictionary<SimHashes, CombustionFuel>();

		private static float energyScale = 1f;
		private static float minOxygenRatio = 0.5f;
		private static float drownKg = 5f;
		private static int entrainDepth = 2;

		/// <summary>
		/// Multiplies every heating value. 1 is physical. ONI's own burners run far below that
		/// (Klei's Smoker releases about 48 kJ per kg of wood; real wood about 18 MJ), so a gameplay
		/// mod sets the scale its buildings are balanced at -- the in-game value is to be chosen with
		/// the Smoker. Not saved: set it once per game start. Must be finite and >= 0.
		/// </summary>
		public static float EnergyScale
		{
			get { return energyScale; }
			set
			{
				if (value >= 0f && !float.IsInfinity(value))
				{
					energyScale = value;
				}
			}
		}

		/// <summary>
		/// The fraction of its oxygen need a burn must be offered to stay lit, 0 to 1. Default 0.5:
		/// a wood fire at the limit still burns but leaves about a quarter of its mass as soot.
		/// </summary>
		public static float MinOxygenRatio
		{
			get { return minOxygenRatio; }
			set
			{
				if (!float.IsNaN(value))
				{
					minOxygenRatio = Mathf.Clamp01(value);
				}
			}
		}

		/// <summary>
		/// Liquid in a burn's OWN cell that puts it out, kg. Default 5. Less is a puddle: a fire's own steam
		/// condenses grams of water onto its floor, and the burn boils that off first
		/// rather than going out. Neighbours do not count: a flame in a gas cell beside water is
		/// still in gas. Not saved. Must be finite and >= 0.
		/// </summary>
		public static float DrownKg
		{
			get { return drownKg; }
			set
			{
				if (value >= 0f && !float.IsInfinity(value))
				{
					drownKg = value;
				}
			}
		}

		/// <summary>
		/// How far a burn's products spread, in steps through cells that take gas. Default 2: the burn cell and up to 12 around it, the order of the
		/// 8 m³ one Stationeers burn mixes into. The products and their heat are shared over the gas
		/// in those cells so that every one rises by the same temperature, instead of each product
		/// landing whole and alone at the flame's temperature. 0 turns entrainment off. Applies only
		/// under <see cref="GasMixtureFacade.BlockedGasAddPolicy.PromoteAndMix"/>; see
		/// <see cref="BurnAt"/>. Not saved. Clamped to 0..4.
		/// </summary>
		public static int EntrainDepth
		{
			get { return entrainDepth; }
			set { entrainDepth = Mathf.Clamp(value, 0, MaxEntrainDepth); }
		}

		private const int MaxEntrainDepth = 4;

		/// <summary>
		/// Whether a burn at <paramref name="cell"/> is drowned: the cell is liquid and holds at
		/// least <see cref="DrownKg"/>. <see cref="BurnAt"/> asks this when a burn is asked for and
		/// again when its oxygen comes back; a building with its own fire (a campfire) asks it of
		/// its fire's cell. Reads the published grid. Game thread.
		/// </summary>
		public static bool IsDrowned(int cell)
		{
			return Grid.IsValidCell(cell) && Grid.IsLiquid(cell) && Grid.Mass[cell] >= drownKg;
		}

		/// <summary>Every registered fuel.</summary>
		public static IEnumerable<CombustionFuel> Fuels
		{
			get { return fuels.Values; }
		}

		/// <summary>
		/// Add or replace a fuel's row. The last registration for an element wins, so a mod can
		/// rebalance a row another mod shipped; it is logged when that happens.
		/// </summary>
		public static void Register(CombustionFuel fuel)
		{
			if (fuel == null)
			{
				return;
			}
			if (fuels.ContainsKey(fuel.Fuel))
			{
				FrameworkLog.Info("Combustion: row for " + fuel.Fuel + " replaced");
			}
			fuels[fuel.Fuel] = fuel;
		}

		/// <summary>The row for <paramref name="element"/>, if one is registered.</summary>
		public static bool TryGet(SimHashes element, out CombustionFuel fuel)
		{
			return fuels.TryGetValue(element, out fuel);
		}

		/// <summary>Free oxygen a complete burn of <paramref name="kg"/> of
		/// <paramref name="fuel"/> needs, kg. 0 for a fuel with no row.</summary>
		public static float OxygenNeededKg(SimHashes fuel, float kg)
		{
			CombustionFuel row;
			if (!fuels.TryGetValue(fuel, out row) || !(kg > 0f))
			{
				return 0f;
			}
			return (float)(NeedPerKg(row) * kg);
		}

		/// <summary>
		/// Burn <paramref name="kg"/> of <paramref name="fuel"/> with up to
		/// <paramref name="oxygenOfferedKg"/> of free oxygen. Arithmetic only: nothing in the world
		/// changes. Extinguished (and nothing used) for a fuel with no row, a non-positive amount,
		/// or too little oxygen.
		/// </summary>
		public static BurnResult Burn(SimHashes fuel, float kg, float oxygenOfferedKg)
		{
			CombustionFuel row;
			if (!fuels.TryGetValue(fuel, out row) || !(kg > 0f) || float.IsInfinity(kg))
			{
				return Out(0f);
			}
			return Burn(row, kg, oxygenOfferedKg);
		}

		/// <summary><see cref="Burn(SimHashes, float, float)"/> against a row in hand, registered
		/// or not.</summary>
		public static BurnResult Burn(CombustionFuel row, float kg, float oxygenOfferedKg)
		{
			if (row == null || !(kg > 0f) || float.IsInfinity(kg))
			{
				return Out(0f);
			}
			double offered = oxygenOfferedKg > 0f && !float.IsInfinity(oxygenOfferedKg)
				? oxygenOfferedKg : 0.0;

			double c = row.Carbon * (double)kg;
			double h = row.Hydrogen * (double)kg;
			double fuelO = row.Oxygen * (double)kg;
			double ash = row.Ash * (double)kg;
			double cleanSoot = c * row.CleanSootFraction;
			double burnable = c - cleanSoot;

			// Oxygen per kg: water is H2O (16/2.016 = 7.94 kg of O per kg of H; the 8 every
			// combustion text uses is close enough and keeps the products' masses exact against
			// each other, since what is not O is H by construction). CO2 is 32/12 kg of O per kg
			// of C.
			double oForH = 8.0 * h;
			double oForC = burnable * 32.0 / 12.0;
			double need = Math.Max(0.0, oForH + oForC - fuelO);
			double used = Math.Min(offered, need);

			if (need > 0.0 && used < minOxygenRatio * need)
			{
				return Out((float)need);
			}
			double pool = fuelO + used;
			if (pool < oForH)
			{
				// Not even the hydrogen burns: no flame. Only reachable with a very low ratio.
				return Out((float)need);
			}

			double carbonBurned = Math.Min(burnable, (pool - oForH) * 12.0 / 32.0);
			double surplusO = Math.Max(0.0, pool - oForH - carbonBurned * 32.0 / 12.0);
			double soot = cleanSoot + (burnable - carbonBurned);

			var products = new List<CombustionProduct>(3);
			if (carbonBurned > 0.0)
			{
				products.Add(new CombustionProduct(SimHashes.CarbonDioxide,
					(float)(carbonBurned * 44.0 / 12.0)));
			}
			if (h > 0.0)
			{
				products.Add(new CombustionProduct(row.HydrogenProduct, (float)(9.0 * h)));
			}
			if (surplusO > 0.0)
			{
				products.Add(new CombustionProduct(SimHashes.Oxygen, (float)surplusO));
			}

			double heat = Math.Max(0.0, row.HeatingValueJPerKg * (double)kg
				- soot * CarbonHeatingValueJPerKg) * energyScale;

			return new BurnResult
			{
				Extinguished = false,
				FuelKg = kg,
				OxygenUsedKg = (float)used,
				OxygenNeededKg = (float)need,
				Products = products.ToArray(),
				SootKg = (float)soot,
				AshKg = (float)ash,
				CleanBurn = burnable > 0.0 ? (float)(carbonBurned / burnable) : 1f,
				HeatJ = heat,
			};
		}

		private static BurnResult Out(float need)
		{
			return new BurnResult
			{
				Extinguished = true,
				OxygenNeededKg = need,
				Products = new CombustionProduct[0],
				CleanBurn = 0f,
			};
		}

		private static double NeedPerKg(CombustionFuel row)
		{
			double burnable = row.Carbon * (1.0 - row.CleanSootFraction);
			return Math.Max(0.0, 8.0 * row.Hydrogen + burnable * 32.0 / 12.0 - row.Oxygen);
		}

		// ------------------------------------------------------------------ in the world

		/// <summary>Totals over every <see cref="BurnAt"/> since load, for a rig's ledger.</summary>
		public static double FuelBurnedKg { get; private set; }

		/// <summary>Oxygen drawn out of the world by <see cref="BurnAt"/> and used, kg.</summary>
		public static double OxygenUsedKg { get; private set; }

		/// <summary>Gas products put into the world by <see cref="BurnAt"/>, kg.</summary>
		public static double ProductsKg { get; private set; }

		/// <summary>Soot and ash sent to the air by <see cref="BurnAt"/>, kg.</summary>
		public static double ParticulateKg { get; private set; }

		/// <summary>Heat released by <see cref="BurnAt"/>, J, scaled.</summary>
		public static double HeatJ { get; private set; }

		/// <summary>Heat <see cref="BurnAt"/> could not deliver under the sim's temperature
		/// ceiling, J. Any non-zero value is energy lost and a balance problem to fix. Signed from
		/// 0.83: an entrained share sent to a cell far colder than the rest is held at 1 K, and the
		/// heat that adds is booked here as a negative amount (not expected in practice).</summary>
		public static double ClampedHeatJ { get; private set; }

		/// <summary>Particulate <see cref="BurnAt"/> could not send because
		/// <see cref="Particulate.Available"/> is false, kg. Matter lost; never silent.</summary>
		public static double UnsentParticulateKg { get; private set; }

		/// <summary>Adds (products, refunded oxygen, particulate) that found no gas or vacuum cell among
		/// the burn's cell and its four neighbours and went to the nearest one within two
		/// instead -- a burn flooded while its draw was in flight.</summary>
		public static long ExhaustRedirected { get; private set; }

		/// <summary>Adds with no gas or vacuum cell within two of the burn: sent to the burn's
		/// cell anyway, where the sim may delete them. Should stay 0.</summary>
		public static long ExhaustBlocked { get; private set; }

		/// <summary>Cells the products of <see cref="BurnAt"/> were shared over, summed over burns
		/// (<see cref="BurnResult.EntrainedCells"/>).</summary>
		public static long EntrainedCells { get; private set; }

		/// <summary>The gas heat capacity those cells held when each burn completed, kJ/K, summed
		/// over burns: divide by the entrained burns for the typical air one burn heats.
		///</summary>
		public static double EntrainedHeatCapacityKJ { get; private set; }

		/// <summary>Product adds placed whole, one product to a cell, although entrainment was on
		/// (policy and depth), because no cell within <see cref="EntrainDepth"/> held any gas when
		/// the burn completed -- typically a burn whose draw emptied the air around it. Those
		/// products land at the flame's temperature, a hot pocket until the air flows back. Should
		/// stay near 0.</summary>
		public static long EntrainVacuumSends { get; private set; }

		/// <summary>Rooms a burn promoted, with their gas, before its first entrained send
		/// (<see cref="GasMixtureFacade.PromoteRoomWithGas"/>), summed over burns.</summary>
		public static long RoomsPromotedForEntrain { get; private set; }

		/// <summary>The vanilla gas those promotions moved into the mixture, kg.</summary>
		public static double PromotedForEntrainKg { get; private set; }

		/// <summary>Burns that would have promoted their room first but could not, because the
		/// SimDLL predates <c>SIM_PromoteRoomWithGas</c>: their shares fall back to the older
		/// path, where an add into a vanilla gas cell can evict that cell's air. Should stay 0 on
		/// a SimDLL that has it.</summary>
		public static long EntrainUnpromotedBurns { get; private set; }

		/// <summary>Burns that went out drowned (<see cref="BurnResult.Drowned"/>).</summary>
		public static long DrownedBurns { get; private set; }

		/// <summary>Liquid the burns boiled out of their own cells, kg, as the sim gave it up.
		/// It went into the world as its gas at its boiling point.</summary>
		public static double BoiledKg { get; private set; }

		/// <summary>Heat the burns spent boiling, J: for each kilogram boiled, the liquid's heat to
		/// its boiling point plus its latent heat of vaporisation. A heat ledger that sums c x T over
		/// the gas sees the sensible part in the steam and must add <see cref="BoiledKg"/> x the
		/// latent heat itself.</summary>
		public static double BoilHeatJ { get; private set; }

		/// <summary>Heat planned for boiling that the sim's answer did not use, J, returned to the
		/// steam's cell with <c>SimMessages.ModifyEnergy</c> so none is lost. Signed: negative when
		/// the liquid was colder than the published grid said.</summary>
		public static double BoilRefundJ { get; private set; }

		/// <summary>Burns over a liquid that boils into a gas PLUS an ore (polluted water, brine).
		/// Not boiled in this version: their heat goes to the products as before.
		///</summary>
		public static long BoilSkipped { get; private set; }

		/// <summary>Burns <see cref="BurnAt"/> started whose oxygen draw has not come back yet.</summary>
		public static int PendingBurns
		{
			get { return pending.Count; }
		}

		/// <summary>Particulate waiting for its gas to land before it is sent.</summary>
		public static int PendingParticulate
		{
			get { return deferred.Count; }
		}

		private struct PendingBurn
		{
			public int Cell;
			public CombustionFuel Row;
			public float FuelKg;
			public float FuelTemperatureK;
			public Action<BurnResult> Done;
		}

		private struct DeferredParticulate
		{
			public long AfterTick;
			public int Cell;
			public float SootKg;
			public float AshKg;
		}

		private static readonly Dictionary<int, PendingBurn> pending =
			new Dictionary<int, PendingBurn>();
		private static readonly List<DeferredParticulate> deferred =
			new List<DeferredParticulate>();
		private static Action<global::Sim.MassConsumedCallback, object> consumedCallback;
		private static Action<global::Sim.MassConsumedCallback, object> boilCallback;

		// A boil planned when a burn completed, waiting for the sim to say what it took.
		private sealed class PendingBoil
		{
			public int Cell;
			public int Slot;
			public SimHashes Gas;
			public float PlanKg;
			public float BoilingK;
			public double CostKJPerKg;
			public float LiquidHeatCapacity;
			public float LatentKJPerKg;
		}
		private static bool installed;

		/// <summary>
		/// Raised for every <see cref="BurnAt"/> burn once it has been computed and its products
		/// sent, with the burn's cell and result -- lit or extinguished (check
		/// <see cref="BurnResult.Extinguished"/>). For anything that reacts to a fire: a visual, a
		/// sound, a sensor. <see cref="Fires"/> already keeps the continuous per-cell view; read that
		/// instead of averaging these yourself. A handler that throws is logged and the rest still
		/// run. Game thread.
		/// </summary>
		public static event Action<int, BurnResult> Burned;

		/// <summary>Whether <see cref="Install"/> has run. <see cref="BurnAt"/> refuses until it has.</summary>
		public static bool Installed
		{
			get { return installed; }
		}

		/// <summary>
		/// Arm <see cref="BurnAt"/>. Installs <see cref="SimExtFrame"/>'s per-tick binder, which
		/// is what sends a burn's particulate one tick after its gas. Idempotent; call from a
		/// mod's OnLoad with its Harmony instance. <see cref="Burn"/> needs none of this.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			SimExtFrame.Install(harmony);
			SimExtFrame.Bound += OnBound;
			installed = true;
		}

		/// <summary>
		/// Burn <paramref name="fuelKg"/> of <paramref name="fuel"/> at <paramref name="cell"/>,
		/// drawing oxygen from the gas cells around it. The caller has already taken the fuel from
		/// wherever it was; if <paramref name="done"/> reports the burn extinguished, nothing
		/// burned and the fuel is the caller's again.
		///
		/// In order, and every step queued like any sim message:
		/// <list type="number">
		/// <item>the oxygen need is drawn with vanilla's own <c>SimMessages.ConsumeMass</c> over a
		/// flood of depth <paramref name="oxygenRadius"/> (1 is the cell alone, vanilla's
		/// convention);</item>
		/// <item>when the draw comes back, the burn is computed against what was actually drawn;
		/// oxygen it did not use goes back into the cell at the temperature it came out at;</item>
		/// <item>the gas products, carrying the heat released plus the sensible heat of the fuel and
		/// oxygen, are MIXED INTO THE AIR AROUND THE BURN: shared over the gas in
		/// the cells within <see cref="EntrainDepth"/> steps, in proportion to each cell's gas heat
		/// capacity, each share sent hot enough that every one of those cells rises by the same
		/// temperature (<see cref="BurnResult.MixTemperatureK"/>). Under the
		/// <see cref="GasMixtureFacade.BlockedGasAddPolicy.Vanilla"/> policy, with
		/// <see cref="EntrainDepth"/> 0, or with no gas within reach, each product instead goes
		/// whole into its own open cell -- the burn cell, then above, left, right, below -- as
		/// earlier framework versions did;</item>
		/// <item>one tick later, once the gas is there to carry it, the soot and ash go into the
		/// same air as <see cref="Particulate"/>: shared by the same weights when the products
		/// were, else into the burn cell's air.</item>
		/// </list>
		///
		/// A gas added onto a different gas that cannot be pushed aside is DELETED by vanilla's
		/// <c>AddIntoBlockedCell</c> unless the blocked-add policy promotes it
		/// (<see cref="GasMixtureFacade.SetBlockedGasAddPolicy"/>); Mod 1 turns that on, and a
		/// caller that runs without Mod 1 should too. Entrainment needs it: a share sent onto a
		/// cell of another gas is a blocked add, and vanilla would delete the smaller of the two.
		///
		/// WATER. A burn whose own cell holds at
		/// least <see cref="DrownKg"/> of liquid goes out drowned (<see cref="BurnResult.Drowned"/>):
		/// checked here, when no oxygen is drawn and <paramref name="done"/> runs at once, and again
		/// when the oxygen comes back, when all of it is returned. Under that, the burn's released
		/// heat goes first into boiling its cell's liquid; the gas is born at the boiling point into
		/// an open cell, and only the rest heats the products.
		///
		/// Returns false, sending nothing, when not installed, the fuel has no row, the amount is
		/// not positive or the cell is invalid. Game thread only.
		/// </summary>
		public static bool BurnAt(int cell, SimHashes fuel, float fuelKg, float fuelTemperatureK,
			byte oxygenRadius, Action<BurnResult> done)
		{
			CombustionFuel row;
			if (!installed || !fuels.TryGetValue(fuel, out row) || !(fuelKg > 0f)
				|| float.IsInfinity(fuelKg) || !Grid.IsValidCell(cell) || Game.Instance == null)
			{
				return false;
			}
			var burn = new PendingBurn
			{
				Cell = cell,
				Row = row,
				FuelKg = fuelKg,
				FuelTemperatureK = fuelTemperatureK > 0f ? fuelTemperatureK : 293.15f,
				Done = done,
			};
			float need = (float)NeedPerKg(row) * fuelKg;
			if (IsDrowned(cell))
			{
				// Nothing to draw for a fire under water. The caller's "went out" path runs now.
				Deliver(burn, DrownedResult(need));
				return true;
			}
			if (!(need > 0f))
			{
				// A fuel that brings all its own oxygen. Nothing to draw.
				Complete(burn, 0f, 0f);
				return true;
			}
			if (consumedCallback == null)
			{
				consumedCallback = OnOxygenDrawn;
			}
			var handle = Game.Instance.massConsumedCallbackManager.Add(consumedCallback, null,
				"Combustion");
			pending[handle.index] = burn;
			SimMessages.ConsumeMass(cell, SimHashes.Oxygen, need,
				oxygenRadius > 0 ? oxygenRadius : (byte)1, handle.index);
			return true;
		}

		// Vanilla releases the handle before calling this, so the index is free again: the pending
		// entry has to go now.
		private static void OnOxygenDrawn(global::Sim.MassConsumedCallback cb, object data)
		{
			PendingBurn burn;
			if (!pending.TryGetValue(cb.callbackIdx, out burn))
			{
				return;
			}
			pending.Remove(cb.callbackIdx);
			Complete(burn, cb.mass > 0f ? cb.mass : 0f, cb.temperature);
		}

		private static void Complete(PendingBurn burn, float drawnKg, float drawnTemperatureK)
		{
			int cell = burn.Cell;
			if (IsDrowned(cell))
			{
				// The second look: the cell flooded while the draw was in flight (the cells a
				// burn's steam condenses into change inside exactly that frame). Nothing burns; all
				// the oxygen goes back.
				BurnResult drowned = DrownedResult((float)NeedPerKg(burn.Row) * burn.FuelKg);
				if (drawnKg > 0f)
				{
					SimMessages.AddRemoveSubstance(OpenCell(cell, 0), SimHashes.Oxygen,
						CellEventLogger.Instance.ExhaustSimUpdate, drawnKg, drawnTemperatureK,
						byte.MaxValue, 0);
				}
				Deliver(burn, drowned);
				return;
			}
			BurnResult r = Burn(burn.Row, burn.FuelKg, drawnKg);
			r.OxygenTemperatureK = drawnKg > 0f ? drawnTemperatureK : 0f;

			float unused = drawnKg - r.OxygenUsedKg;
			if (unused > 0f)
			{
				SimMessages.AddRemoveSubstance(OpenCell(cell, 0), SimHashes.Oxygen,
					CellEventLogger.Instance.ExhaustSimUpdate, unused, drawnTemperatureK,
					byte.MaxValue, 0);
			}

			if (!r.Extinguished)
			{
				// Energy in, kJ (ONI heat capacities are kJ/(kg K)): the heat released, plus the
				// sensible heat of the fuel that became gas and of the oxygen. The particulate is
				// carried by the gas but holds no heat of its own in the sim, so the fuel mass it
				// took is left out of the sensible term and the books still close on the gas.
				float particulate = r.SootKg + r.AshKg;
				double inKJ = r.HeatJ / 1000.0
					+ Math.Max(0f, burn.FuelKg - particulate) * HeatCapacity(burn.Row.Fuel)
						* burn.FuelTemperatureK
					+ r.OxygenUsedKg * HeatCapacity(SimHashes.Oxygen) * drawnTemperatureK;
				// The heat released boils the burn cell's own puddle first. Only the released
				// heat is offered, never the sensible heat of what went in, which stays with the
				// products. What it costs leaves the products' energy here and arrives as steam
				// when the sim answers (OnBoilDrawn).
				r.BoiledKg = PlanBoil(cell, r);
				if (r.BoiledKg > 0f)
				{
					inKJ -= r.BoiledKg * lastBoil.CostKJPerKg;
				}
				double capacity = 0.0;
				foreach (CombustionProduct p in r.Products)
				{
					capacity += p.Kg * HeatCapacity(p.Element);
				}
				double t = capacity > 0.0 ? inKJ / capacity : drawnTemperatureK;
				double ceiling = global::Sim.MaxTemperature - 1.0;
				if (t > ceiling)
				{
					r.ClampedHeatJ = (t - ceiling) * capacity * 1000.0;
					ClampedHeatJ += r.ClampedHeatJ;
					t = ceiling;
				}
				r.ProductTemperatureK = (float)t;

				int shared = 0;
				if (entrainDepth > 0 && capacity > 0.0
					&& GasMixtureFacade.CurrentBlockedGasAddPolicy
						== GasMixtureFacade.BlockedGasAddPolicy.PromoteAndMix)
				{
					shared = Entrain(cell, ref r, t, capacity);
					if (shared == 0)
					{
						EntrainVacuumSends += r.Products.Length;
					}
				}
				if (shared == 0)
				{
					for (int i = 0; i < r.Products.Length; i++)
					{
						SimMessages.AddRemoveSubstance(OpenCell(cell, i), r.Products[i].Element,
							CellEventLogger.Instance.ExhaustSimUpdate, r.Products[i].Kg,
							r.ProductTemperatureK, byte.MaxValue, 0);
						ProductsKg += r.Products[i].Kg;
					}
				}

				if (particulate > 0f)
				{
					if (Particulate.Available)
					{
						// THE GAS HAS TO BE THERE FIRST. The sim refuses particulate on a cell
						// holding no gas, and a burn that drew a small room's oxygen may have left
						// its own cell empty. The products above land on the next frame; extension
						// messages drain BEFORE ModifyCell in a frame (DrainQueue, sim/simdll.cpp),
						// so particulate sent now would meet the empty cell. Sent from the next
						// bind instead, it lands a frame after the gas. Entrained, it is shared by
						// the products' weights (E-6), so the soot goes where the smoke went.
						if (shared > 0)
						{
							double sootLeft = r.SootKg, ashLeft = r.AshKg;
							for (int k = 0; k < shared; k++)
							{
								// The last share takes the remainder, as for the products.
								double soot = k == shared - 1 ? sootLeft : r.SootKg * mixWeight[k];
								double ash = k == shared - 1 ? ashLeft : r.AshKg * mixWeight[k];
								sootLeft -= soot;
								ashLeft -= ash;
								deferred.Add(new DeferredParticulate
								{
									AfterTick = SimExtFrame.TickId,
									Cell = mixCells[k],
									SootKg = (float)soot,
									AshKg = (float)ash,
								});
							}
						}
						else
						{
							deferred.Add(new DeferredParticulate
							{
								AfterTick = SimExtFrame.TickId,
								Cell = OpenCell(cell, 0),
								SootKg = r.SootKg,
								AshKg = r.AshKg,
							});
						}
					}
					else
					{
						UnsentParticulateKg += particulate;
					}
				}

				FuelBurnedKg += r.FuelKg;
				OxygenUsedKg += r.OxygenUsedKg;
				HeatJ += r.HeatJ;
			}

			Deliver(burn, r);
		}

		// What every burn ends with, lit, starved or drowned: the fire view, the event, the
		// caller's callback.
		private static void Deliver(PendingBurn burn, BurnResult r)
		{
			int cell = burn.Cell;
			if (r.Drowned)
			{
				DrownedBurns++;
			}
			Element fuelElement = ElementLoader.FindElementByHash(burn.Row.Fuel);
			Fires.OnBurn(cell, r, fuelElement != null && fuelElement.IsGas);
			Action<int, BurnResult> burned = Burned;
			if (burned != null)
			{
				try
				{
					burned(cell, r);
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Combustion: a Burned handler threw: " + e);
				}
			}

			if (burn.Done != null)
			{
				try
				{
					burn.Done(r);
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Combustion: a burn's callback threw: " + e);
				}
			}
		}

		private static BurnResult DrownedResult(float need)
		{
			BurnResult r = Out(need);
			r.Drowned = true;
			return r;
		}

		// The boil PlanBoil last planned, for Complete's energy arithmetic.
		private static PendingBoil lastBoil;

		// F3b. Plans the boil of the burn cell's liquid and asks the sim for it; returns the kg
		// planned, 0 for none. The liquid is TAKEN with ConsumeMass (radius 1, the cell alone)
		// rather than trusted from the published grid, which is a frame old: the answer, in
		// OnBoilDrawn, is what becomes steam.
		private static float PlanBoil(int cell, BurnResult r)
		{
			if (!(r.HeatJ > 0.0) || !Grid.IsValidCell(cell) || !Grid.IsLiquid(cell)
				|| Game.Instance == null)
			{
				return 0f;
			}
			float mass = Grid.Mass[cell];
			Element liquid = Grid.Element[cell];
			if (!(mass > 0f) || liquid == null)
			{
				return 0f;
			}
			Element gas = liquid.highTempTransition;
			if (gas == null || !gas.IsGas)
			{
				return 0f;
			}
			if (liquid.highTempTransitionOreID != SimHashes.Vacuum
				&& liquid.highTempTransitionOreMassConversion > 0f)
			{
				// A liquid that boils into a gas and an ore is not boiled in this version.
				BoilSkipped++;
				return 0f;
			}
			float latentJPerKg;
			if (!MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg(liquid.id,
				out latentJPerKg) || !(latentJPerKg > 0f))
			{
				BoilSkipped++;
				return 0f;
			}
			float boilingK = liquid.highTemp;
			float c = liquid.specificHeatCapacity > 0f ? liquid.specificHeatCapacity : 1f;
			double cost = c * Math.Max(0.0, boilingK - Grid.Temperature[cell]) + latentJPerKg / 1000.0;
			double plan = Math.Min(mass, r.HeatJ / 1000.0 / cost);
			if (!(plan > 0.0))
			{
				return 0f;
			}
			int slot = r.Products.Length;
			for (int i = 0; i < r.Products.Length; i++)
			{
				if (r.Products[i].Element == gas.id)
				{
					slot = i;
					break;
				}
			}
			lastBoil = new PendingBoil
			{
				Cell = cell,
				Slot = slot,
				Gas = gas.id,
				PlanKg = (float)plan,
				BoilingK = boilingK,
				CostKJPerKg = cost,
				LiquidHeatCapacity = c,
				LatentKJPerKg = latentJPerKg / 1000f,
			};
			if (boilCallback == null)
			{
				boilCallback = OnBoilDrawn;
			}
			var handle = Game.Instance.massConsumedCallbackManager.Add(boilCallback, lastBoil,
				"Combustion boil");
			SimMessages.ConsumeMass(cell, liquid.id, lastBoil.PlanKg, 1, handle.index);
			return lastBoil.PlanKg;
		}

		// The sim's answer. What it took becomes the gas, at the boiling point, in the slot of
		// the burn's own product of that gas (so it merges there) or the next free one. The heat
		// planned for liquid it did not give up -- or owed because the liquid was colder than the
		// grid said -- goes to that cell as energy, so the burn's heat is placed exactly once.
		private static void OnBoilDrawn(global::Sim.MassConsumedCallback cb, object data)
		{
			var boil = data as PendingBoil;
			if (boil == null)
			{
				return;
			}
			float got = cb.mass > 0f ? cb.mass : 0f;
			int target = OpenCell(boil.Cell, boil.Slot);
			double spentKJ = 0.0;
			if (got > 0f)
			{
				float fromK = cb.temperature > 0f ? cb.temperature : boil.BoilingK;
				spentKJ = got * (boil.LiquidHeatCapacity * Math.Max(0.0, boil.BoilingK - fromK)
					+ boil.LatentKJPerKg);
				SimMessages.AddRemoveSubstance(target, boil.Gas,
					CellEventLogger.Instance.ExhaustSimUpdate, got, boil.BoilingK, byte.MaxValue, 0);
				BoiledKg += got;
				BoilHeatJ += spentKJ * 1000.0;
			}
			double refundKJ = boil.PlanKg * boil.CostKJPerKg - spentKJ;
			if (refundKJ != 0.0)
			{
				SimMessages.ModifyEnergy(target, (float)refundKJ, BoilEnergyCeilingK,
					SimMessages.EnergySourceID.Burner);
				BoilRefundJ += refundKJ * 1000.0;
			}
		}

		// The ModifyEnergy ceiling for a boil's refund: the sim's own, so it never clamps one.
		private const float BoilEnergyCeilingK = 10000f;

		private static void OnBound()
		{
			Fires.Prune();
			if (deferred.Count == 0)
			{
				return;
			}
			long tick = SimExtFrame.TickId;
			for (int i = deferred.Count - 1; i >= 0; i--)
			{
				DeferredParticulate d = deferred[i];
				if (tick <= d.AfterTick)
				{
					continue;
				}
				deferred.RemoveAt(i);
				if (d.SootKg > 0f && Particulate.Emit(d.Cell, ParticulateLane.Soot, d.SootKg))
				{
					ParticulateKg += d.SootKg;
				}
				else if (d.SootKg > 0f)
				{
					UnsentParticulateKg += d.SootKg;
				}
				if (d.AshKg > 0f && Particulate.Emit(d.Cell, ParticulateLane.Ash, d.AshKg))
				{
					ParticulateKg += d.AshKg;
				}
				else if (d.AshKg > 0f)
				{
					UnsentParticulateKg += d.AshKg;
				}
			}
		}

		/// <summary>Zero the running totals, for a rig starting its window. Pending burns and
		/// particulate still complete and count from here.</summary>
		public static void ResetTotals()
		{
			FuelBurnedKg = 0.0;
			OxygenUsedKg = 0.0;
			ProductsKg = 0.0;
			ParticulateKg = 0.0;
			HeatJ = 0.0;
			ClampedHeatJ = 0.0;
			UnsentParticulateKg = 0.0;
			ExhaustRedirected = 0;
			ExhaustBlocked = 0;
			EntrainedCells = 0;
			EntrainedHeatCapacityKJ = 0.0;
			EntrainVacuumSends = 0;
			RoomsPromotedForEntrain = 0;
			PromotedForEntrainKg = 0.0;
			EntrainUnpromotedBurns = 0;
			DrownedBurns = 0;
			BoiledKg = 0.0;
			BoilHeatJ = 0.0;
			BoilRefundJ = 0.0;
			BoilSkipped = 0;
		}

		// ---------------------------------------------------------------- entrainment (0.83)

		// A cell holding under this share of the entrained heat capacity is left out and the
		// rest renormalised: the cells a burn's own draw just emptied hold grams, and sharing the
		// products down to grams buys sends, not physics. The air flows back into them at the
		// mixed temperature.
		private const double MinEntrainShare = 0.005;

		// Scratch for one burn at a time (game thread): the flood, each cell's gas heat capacity
		// (kJ/K) and temperature, and the shares the particulate follows a tick later.
		private static readonly int[] floodCells = new int[2 * MaxEntrainDepth * MaxEntrainDepth
			+ 2 * MaxEntrainDepth + 1];
		private static readonly int[] mixCells = new int[floodCells.Length];
		private static readonly double[] mixCapacity = new double[floodCells.Length];
		private static readonly double[] mixTemperature = new double[floodCells.Length];
		private static readonly double[] mixWeight = new double[floodCells.Length];
		private static readonly ushort[] compSpecies = new ushort[GasMixtureFacade.MaxSpeciesPerCell];
		private static readonly float[] compKg = new float[GasMixtureFacade.MaxSpeciesPerCell];

		// FIRE HEAT. The products go out over the gas within EntrainDepth steps of the burn, each
		// cell taking a share w_i = C_i / C of every product (C_i its gas heat capacity, C their
		// sum), so the heat lands in the air the way a Stationeers burn lands in its cell's one
		// mixture.
		//
		// Every cell rises by the SAME dT. With P the products' heat capacity, t their own
		// temperature (inKJ / P, already clamped) and Tbar = sum C_i T_i / C, energy closes when
		//     dT = (t - Tbar) P / (C + P)
		// and cell i lands at T_i + dT when its share arrives at
		//     T_send,i = t + (T_i - Tbar)
		// (from C_i T_i + w_i P T_send,i = (C_i + w_i P)(T_i + dT)). So the shares' mass-weighted
		// mean is t, ProductTemperatureK keeps its meaning (the flame's temperature), and a cell
		// hotter than the rest is never sent colder gas. When the cells share one temperature
		// this is the one-mixture formula exactly (T_mix = (sum C_i T_i + E) / (C + P)); written
		// against each cell's own temperature, that single T_mix would send a hot cell gas below
		// its own temperature (below 0 K beside a cold one), so this keeps E-2's one rise, which
		// is what the ruling asks for ("each receiving cell rises by the SAME temperature").
		//
		// E-3a: the heat rides with the mass. A share sent at T_send > the ceiling is clamped and
		// the excess booked in ClampedHeatJ, as for t itself. Returns the cells used (0: no gas in
		// reach, so the caller places the products whole and counts EntrainVacuumSends).
		private static int Entrain(int cell, ref BurnResult r, double t, double capacity)
		{
			int found = Flood(cell);
			PromoteBeforeEntrain(found);
			double c = 0.0;
			int n = 0;
			for (int k = 0; k < found; k++)
			{
				double ck, tk;
				if (GasHeatCapacity(floodCells[k], out ck, out tk))
				{
					mixCells[n] = floodCells[k];
					mixCapacity[n] = ck;
					mixTemperature[n] = tk;
					c += ck;
					n++;
				}
			}
			if (n == 0 || !(c > 0.0))
			{
				return 0;
			}
			// Leave out the near-empty cells, then renormalise over the rest.
			int kept = 0;
			double cKept = 0.0;
			for (int k = 0; k < n; k++)
			{
				if (mixCapacity[k] >= MinEntrainShare * c)
				{
					mixCells[kept] = mixCells[k];
					mixCapacity[kept] = mixCapacity[k];
					mixTemperature[kept] = mixTemperature[k];
					cKept += mixCapacity[k];
					kept++;
				}
			}
			n = kept;
			c = cKept;
			double weighted = 0.0;
			for (int k = 0; k < n; k++)
			{
				mixWeight[k] = mixCapacity[k] / c;
				weighted += mixCapacity[k] * mixTemperature[k];
			}
			double mean = weighted / c;
			double rise = (t - mean) * capacity / (c + capacity);
			r.MixTemperatureK = (float)(mean + rise);
			r.EntrainedCells = n;

			double ceiling = global::Sim.MaxTemperature - 1.0;
			foreach (CombustionProduct p in r.Products)
			{
				double left = p.Kg;
				for (int k = 0; k < n; k++)
				{
					// The last share takes what rounding left, so the products' mass closes exactly.
					double kg = k == n - 1 ? left : p.Kg * mixWeight[k];
					left -= kg;
					if (!(kg > 0.0))
					{
						continue;
					}
					double send = t + (mixTemperature[k] - mean);
					double sent = Math.Min(Math.Max(send, 1.0), ceiling);
					if (sent != send)
					{
						// Heat the share could not carry: positive over the ceiling, negative (heat
						// added) under the 1 K floor. Either way booked, never silent.
						double lostJ = (send - sent) * kg * HeatCapacity(p.Element) * 1000.0;
						r.ClampedHeatJ += lostJ;
						ClampedHeatJ += lostJ;
					}
					SimMessages.AddRemoveSubstance(mixCells[k], p.Element,
						CellEventLogger.Instance.ExhaustSimUpdate, (float)kg, (float)sent,
						byte.MaxValue, 0);
				}
				ProductsKg += p.Kg;
			}
			EntrainedCells += n;
			EntrainedHeatCapacityKJ += c;
			return n;
		}

		// The shares must MIX into each cell's air, and the policy alone does not make them. A share of
		// a different gas sent into a vanilla gas cell reaches Klei's AddGas, which displaces the
		// cell's whole resident gas into a neighbour whenever it can -- so each ~0.1 g share at the
		// flame's temperature evicted its cell's 80 g of air and took the cell over, and the room
		// was promoted only later, by an add that did find itself blocked (in a
		// campfire test the fire's cells held 0.1-0.6 g at 4164-5051 K, the air doubled up two cells
		// out). Stationeers' gas mixture add mixes and never evicts; this matches it.
		//
		// So any flood cell the published grid still shows holding vanilla gas has its room
		// promoted, with that gas, before a share is sent. Synchronous (SIM_PromoteRoomWithGas), so
		// the shares queued below land in a promoted room and take MixGasIntoPromotedCell. The grid
		// lags the promotion by a frame and still shows the gas, which is what GasHeatCapacity reads
		// next -- the right numbers, since the absorb moved each cell's gas into its own slot. A
		// promoted room's cells read as vacuum, so after the first burn this costs nothing; the one
		// redundant call the lag can cause answers AlreadyPromoted.
		private static void PromoteBeforeEntrain(int found)
		{
			for (int k = 0; k < found; k++)
			{
				int c = floodCells[k];
				Element e = Grid.Element[c];
				if (e == null || !e.IsGas || !(Grid.Mass[c] > 0f))
				{
					continue;
				}
				float movedKg;
				GasMixtureFacade.PromoteWithGasResult result = GasMixtureFacade.PromoteRoomWithGas(c, out movedKg);
				if (result == GasMixtureFacade.PromoteWithGasResult.Unavailable)
				{
					EntrainUnpromotedBurns++;
					return;
				}
				if (result == GasMixtureFacade.PromoteWithGasResult.Promoted)
				{
					RoomsPromotedForEntrain++;
					PromotedForEntrainKg += movedKg;
				}
			}
		}

		// E-1: breadth-first from the burn cell, four-connected, through cells that take gas
		// (Ignition.TakesGas, the rule OpenCell follows), up to EntrainDepth steps. The burn cell
		// itself is the origin whether or not it takes gas, and is listed only if it does. Fills
		// floodCells; returns how many.
		private static int Flood(int cell)
		{
			int count = 0;
			if (Ignition.TakesGas(cell))
			{
				floodCells[count++] = cell;
			}
			// floodCells is also the queue: [frontierStart, frontierEnd) is the last ring added.
			int frontierStart = count;
			ExpandFrom(cell, ref count);
			for (int depth = 2; depth <= entrainDepth; depth++)
			{
				int frontierEnd = count;
				for (int k = frontierStart; k < frontierEnd; k++)
				{
					ExpandFrom(floodCells[k], ref count);
				}
				frontierStart = frontierEnd;
			}
			return count;
		}

		private static void ExpandFrom(int from, ref int count)
		{
			if (entrainDepth < 1)
			{
				return;
			}
			int a = Grid.CellAbove(from), l = Grid.CellLeft(from), rt = Grid.CellRight(from),
				b = Grid.CellBelow(from);
			TryList(a, ref count);
			TryList(l, ref count);
			TryList(rt, ref count);
			TryList(b, ref count);
		}

		private static void TryList(int c, ref int count)
		{
			if (count >= floodCells.Length || !Ignition.TakesGas(c))
			{
				return;
			}
			for (int k = 0; k < count; k++)
			{
				if (floodCells[k] == c)
				{
					return;
				}
			}
			floodCells[count++] = c;
		}

		// A cell's gas heat capacity, kJ/K, and temperature, K: its vanilla gas from the published
		// grid, or, when the grid shows no gas there, its mixture components (GasMixtureFacade). A
		// cell of a promoted room reads as vacuum in the vanilla grid, so the vacuum test finds
		// those; and the mixture reads take the sim's barrier (WaitIdle), so a room nobody promoted
		// pays it only for its empty cells. False for a cell with no gas, or a mixture whose
		// temperature cannot be read.
		private static bool GasHeatCapacity(int c, out double capacityKJ, out double temperatureK)
		{
			capacityKJ = 0.0;
			temperatureK = 0.0;
			Element e = Grid.Element[c];
			float kg = Grid.Mass[c];
			if (e != null && e.IsGas && kg > 0f && Grid.Temperature[c] > 0f)
			{
				capacityKJ = kg * e.specificHeatCapacity;
				temperatureK = Grid.Temperature[c];
				return capacityKJ > 0.0;
			}
			int count = GasMixtureFacade.ReadComposition(c, compSpecies, compKg);
			float mixK;
			if (count <= 0 || !GasMixtureFacade.TryGetTemperature(c, out mixK) || !(mixK > 0f))
			{
				return false;
			}
			for (int k = 0; k < count; k++)
			{
				if (compSpecies[k] < ElementLoader.elements.Count && compKg[k] > 0f)
				{
					capacityKJ += compKg[k] * ElementLoader.elements[compSpecies[k]].specificHeatCapacity;
				}
			}
			temperatureK = mixK;
			return capacityKJ > 0.0;
		}

		private static float HeatCapacity(SimHashes element)
		{
			Element e = ElementLoader.FindElementByHash(element);
			return e != null && e.specificHeatCapacity > 0f ? e.specificHeatCapacity : 1f;
		}

		// The n-th cell of: the cell, above, left, right, below, that takes gas (Ignition.TakesGas:
		// not solid, not liquid), so a burn's products spread over its open neighbours. A cell
		// that is merely not solid is not enough: DOUSE floods a burning box while its oxygen
		// draw is in flight, and gas aimed at the liquid cells is lost (in one test,
		// 5.14 kg of products aimed at liquid against 5.00 kg missing; which sim path drops it is
		// not yet traced, the liquid was not thinned). With none of the five taking gas, the nearest cell
		// within two that does, upward first (Ignition.ReturnCell, the rule unburned fuel already
		// follows); with none at all, the cell itself, counted.
		private static int OpenCell(int cell, int n)
		{
			int[] around = { cell, Grid.CellAbove(cell), Grid.CellLeft(cell), Grid.CellRight(cell),
				Grid.CellBelow(cell) };
			var open = new List<int>(5);
			foreach (int c in around)
			{
				if (Ignition.TakesGas(c))
				{
					open.Add(c);
				}
			}
			if (open.Count > 0)
			{
				return open[n % open.Count];
			}
			int near = Ignition.ReturnCell(cell);
			if (near < 0)
			{
				ExhaustBlocked++;
				return cell;
			}
			ExhaustRedirected++;
			return near;
		}
	}
}
