using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>Where the candidates of an <see cref="Ignition"/> step came from.</summary>
	public enum IgnitionScanSource
	{
		/// <summary>No step has run yet.</summary>
		None,

		/// <summary>The SimDLL's <c>sim.autoignition</c> stream.</summary>
		Native,

		/// <summary>A managed walk of the grid, on a SimDLL without the stream.</summary>
		Managed,
	}

	/// <summary>
	/// GAS THAT CATCHES FIRE. (The smoke system this builds on came from an idea by Kaz.)
	///
	/// <see cref="Combustion.BurnAt"/> burns what a caller hands it. This decides WHEN a fuel gas in
	/// the world burns, and how much, and hands that to <c>BurnAt</c>, so a gas fire and a wood fire
	/// are one code path with one ledger.
	///
	/// <b>THE RULE IS STATIONEERS'</b> (<c>Atmosphere.TryCombust</c>, run for every
	/// atmosphere every tick): an atmosphere burns when it is <b>Sparked</b>, or its fuel is above
	/// that fuel's <b>auto-ignition temperature</b> (Stationeers'
	/// auto-ignition check: CH4 and H2 573.15 K, alcohol 673.15 K, over one mole), and it holds fuel AND
	/// oxidiser. An inflamed atmosphere sparks every world neighbour it mixes gas into
	///, which is how a flame front walks; the Sparked flag lives one tick
	/// (<c>_sparked = false</c> inside TryCombust).
	///
	/// <b>THE ONE STRUCTURAL CHANGE</b>: an ONI cell holds one element, so the
	/// "atmosphere holding fuel and oxidiser" is a FUEL-GAS CELL WITH AN OXIDISER IN ONE OF ITS EIGHT
	/// NEIGHBOURS. The burn happens at that interface, drawing oxygen through <c>BurnAt</c>'s flood.
	/// For the same reason a spark at a cell reaches the fuel cells touching it (its 3x3): a spark
	/// thrown into the air beside a methane pocket is a spark at the interface. Spread is the same
	/// rule applied to a burning cell's four ORTHOGONAL neighbours, the cells ONI gas exchanges
	/// with: each is sparked, and each spark reaches the fuel touching it. So a front crosses a
	/// one-cell gap of oxygen -- which is what a mixed region looks like on ONI's grid, since gases
	/// do not stay layered (measured: a test's methane layer was blotches through the
	/// oxygen within six seconds, and a neighbour-only spread stalled after two cells). A burning
	/// cell does not spark itself (Stationeers' does not either): it stays lit because its burning
	/// neighbours spark it back, or because its own products made it hot enough to auto-ignite.
	///
	/// <b>RATE</b> (as in Stationeers for fuel beside oxidiser; a PREMIXED cell flashes instead, see
	/// <see cref="PremixedFlashes"/>): Stationeers' <c>GetCombustionMultiplierCurved</c>
	///, literally, <c>clamp(0.05 + 1 / (0.002 x)^1.6, 0, 1) / 5</c> with
	/// <c>x = T + 273.15</c> (Stationeers adds <c>ZeroDegrees</c> to a temperature already in kelvin;
	/// kept as written). That is a fraction per Stationeers tick of 0.5 s (GameManager
	/// <c>DefaultTickSpeedMs</c>); here it is compounded over the real game time between steps,
	/// <c>1 - (1 - r)^(dt / 0.5)</c>, so the burn does not depend on ONI's tick length. The fraction
	/// applies to the reactable fuel, <c>min(fuel, oxygen / need)</c>, as Stationeers' Combust does.
	///
	/// <b>WHERE THE CANDIDATES COME FROM.</b> Sparked cells and burning cells' neighbours are a short
	/// list kept here. Auto-ignition needs every hot fuel cell in the world: on a SimDLL with the
	/// <c>sim.autoignition</c> stream (0.50) the sim publishes them once a frame; on an older one a
	/// managed walk of the grid does it, one array read per cell. The native list is the reason the
	/// stream exists; the walk is the fallback.
	///
	/// <b>MATTER CLOSES.</b> The fuel is drawn with vanilla's <c>SimMessages.ConsumeMass</c> (radius 1,
	/// the cell alone), burned with what actually came back, and returned to the cell if the burn
	/// went out (<c>BurnAt</c> takes no fuel itself). One draw per cell in flight at a time.
	///
	/// <b>DETERMINISM.</b> Nothing here draws from a random stream; candidates are acted on in cell
	/// order, so two runs that agree on the grid agree on the fires.
	///
	/// <b>MIXED CELLS BURN TOO.</b> A burn's products land in its own cell, and under the
	/// promote-and-mix gas policy that makes the cell a mixture -- methane, CO2 and pollutant in one
	/// cell, which is Stationeers' atmosphere exactly. Fuel and oxidiser are therefore read from a
	/// cell's mixture when it has one (<see cref="GasMixtureFacade.ReadComposition"/>), and the draw is
	/// the same <c>ConsumeMass</c>, which takes one species out of a promoted cell. Skipping mixtures
	/// was measured to kill every fire after its first burn (in one test: six burns, then
	/// out). <see cref="MixtureBurns"/> counts these.
	///
	/// Liquid fuels are not burned yet.
	///
	/// <b>WHICH OXIDISER</b>. Stationeers burns a fuel with every
	/// oxidiser it has a row for (<c>Combustion.Data[FuelIndex, OxidiserIndex]</c>) at once
	/// (<c>GasMixture</c>), and so does this.
	/// A burn sums each oxidiser around it separately; every one the fuel has a
	/// <see cref="Combustion"/> row for takes a share of the fuel, as much as that oxidiser alone
	/// could burn, and when the shares add past the fuel they are scaled down together. Each share
	/// is its own draw, so a cell can have one draw in flight per oxidiser. Hydrogen beside oxygen
	/// and chlorine burns to steam and HCl side by side; methane beside chlorine alone does not
	/// burn. With oxygen the only oxidiser, the amounts are the ones read before.
	///
	/// <b>SOLID FUELS BURN TOO</b> (sulfur ignites above 505 K
	/// with oxygen in reach). A solid with a <see cref="Combustion"/> row and an auto-ignition row
	/// burns in two places:
	/// <list type="bullet">
	/// <item>a TILE burns at its face. The fuel is drawn from the tile with the same
	/// <c>ConsumeMass</c> (the sim floods solid cells for a solid element and clears the tile when
	/// it is used up, sim/emitters.h), and the burn runs in the orthogonal gas cell holding the
	/// most oxidiser, where its oxygen and its products are. Fuel a burn hands back is dropped there
	/// as debris rather than added into a cell that may have gone to vacuum;</item>
	/// <item>DEBRIS lying in the world (not in storage) burns where it lies. The fuel is taken
	/// from the chunk's own mass, managed side, and handed back to the chunk, or dropped as a new
	/// one if it is gone, when the burn goes out.</item>
	/// </list>
	/// Both use Stationeers' curved rate; a solid never flashes. The sim's auto-ignition scan
	/// reports hot fuel TILES when the SimDLL has it; otherwise, and for debris always, the managed side
	/// finds them. <see cref="SolidBurns"/> counts these draws.
	///
	/// Opt-in: <see cref="Install"/>. Game thread only.
	/// </summary>
	public static class Ignition
	{
		/// <summary><c>ext::kStreamAutoIgnition</c>.</summary>
		public const string AutoIgnitionStream = "sim.autoignition";

		/// <summary><c>ext::kAttrAutoIgnitionK</c>.</summary>
		public const string AutoIgnitionKAttribute = "sim.autoignition_k";

		/// <summary><c>ext::kAttrAutoIgnitionMinKg</c>.</summary>
		public const string AutoIgnitionMinKgAttribute = "sim.autoignition_min_kg";

		/// <summary><c>ext::kAttrOxidiser</c>.</summary>
		public const string OxidiserAttribute = "sim.oxidiser";

		/// <summary>Bytes per <c>sim.autoignition</c> record (<c>AutoIgnitionCandidate</c>).</summary>
		public const int RecordBytes = 16;

		/// <summary>Seconds of game time per Stationeers atmospherics tick, the time base of
		/// <see cref="RatePerStationeersTick"/>.</summary>
		public const float StationeersTickSeconds = 0.5f;

		/// <summary>The fuel mass, kg, that reads as fully combustible in
		/// <see cref="Combustibility"/>. Visual scale only. Default 0.5.</summary>
		public static float CombustibilityFullKg = 0.5f;

		/// <summary>Below this a burn is not started, kg. Keeps a cell from issuing draws for
		/// micrograms. Default 1e-4.</summary>
		public static float MinBurnKg = 1e-4f;

		/// <summary>Oxygen flood depth handed to <see cref="Combustion.BurnAt"/>. Default 3: two
		/// flood steps from the fuel cell, so the diagonal oxygen the ignition test counts is oxygen
		/// the burn can draw (depth 2 reaches only the orthogonal four; an early test returned
		/// fuel from burns that found their oxygen diagonal).</summary>
		public static byte OxygenRadius = 3;

		/// <summary>
		/// Whether every OTHER lit <see cref="Combustion.BurnAt"/> burn -- a campfire, a furnace, any
		/// mod's fire -- sparks its cell (so the fuel gas around it). Stationeers' burning things
		/// spark their atmosphere too. Default true. Ignition's own burns spread by
		/// the orthogonal rule instead and are not counted here.
		/// </summary>
		public static bool SparkFromBurns = true;

		/// <summary>
		/// Whether a PREMIXED cell -- fuel and oxidiser in one mixed cell -- burns its whole
		/// reactable mix in one step instead of at Stationeers' curved rate. Default true.
		///
		/// A deliberate change from Stationeers for premixed cells: at its rate, premixed flames
		/// burn far too long in ONI. Stationeers burns at most a fifth of the reactable mix
		/// per 0.5 s tick, slower the hotter it gets, so a hot premixed pocket decays over tens of
		/// seconds; real premixed gas deflagrates. Fuel beside oxidiser (a diffusion flame, e.g. a
		/// burner at a vent) keeps the Stationeers rate.
		/// </summary>
		public static bool PremixedFlashes = true;

		/// <summary>
		/// Whether a cell sparks its orthogonal neighbours the step its fuel draw is ISSUED, instead
		/// of the step its burn result comes back from the sim (about three steps later). Default
		/// true: one hop per Sim200ms step, each hop reaching a 3x3, so a front crosses about ten
		/// cells a second.
		///
		/// A deliberate change from Stationeers: at its pace a flame front takes far too long to
		/// propagate in ONI. Stationeers' <c>Atmosphere.GiveAtmospheresMixInWorld</c> marks
		/// an inflamed atmosphere's mix neighbours <c>Sparked</c> and they burn on the next 0.5 s
		/// atmos tick: one cell per tick, about two cells a second -- what the result-driven path
		/// gave here (1.87 cells/s live). A draw the sim later returns unburned still sparked its
		/// neighbours; they light only if they have fuel and oxidiser themselves.
		/// </summary>
		public static bool SpreadAtDraw = true;

		/// <summary>
		/// Whether steps run. False holds every fire where it is: no new draws, waiting sparks are
		/// dropped, burns already in flight still complete. A rig closing its books, or a mod that
		/// wants fire off for a while. Default true.
		/// </summary>
		public static bool Enabled = true;

		/// <summary>One fuel gas's auto-ignition row.</summary>
		public struct AutoIgnitionRow
		{
			/// <summary>The fuel GAS.</summary>
			public SimHashes Fuel;

			/// <summary>It ignites on its own ABOVE this, K (strict, as Stationeers' <c>&gt;</c>).</summary>
			public float AutoIgnitionK;

			/// <summary>The least fuel a cell must hold to burn at all, kg (Stationeers' one mole,
			/// converted by the registering mod).</summary>
			public float MinKg;
		}

		/// <summary>An ignition: a cell's first lit burn after a step it did not burn in.</summary>
		public struct IgnitionEvent
		{
			public int Cell;
			public SimHashes Fuel;

			/// <summary>True when it caught by temperature alone, false when it was sparked.</summary>
			public bool Auto;

			/// <summary>The cell's temperature when its draw was issued, K.</summary>
			public float TemperatureK;
		}

		private static readonly Dictionary<SimHashes, AutoIgnitionRow> rows =
			new Dictionary<SimHashes, AutoIgnitionRow>();
		private static readonly Dictionary<SimHashes, float> oxidisers =
			new Dictionary<SimHashes, float>();

		// Per element index, rebuilt when the table or the element list changes.
		private static float[] autoK = new float[0];
		private static float[] minKg = new float[0];
		private static float[] oxidiserWeight = new float[0];
		// Oxidiser kg per element index around one burn: filled by the AddOxidiser* helpers,
		// read and zeroed by TakeShares (or ClearOxidisers). Few oxidisers meet one cell, so
		// the touched list stays short.
		private static float[] oxKg = new float[0];
		private static readonly List<int> oxTouched = new List<int>(4);
		private static bool[] isFuelGas = new bool[0];
		private static bool[] isFuelSolid = new bool[0];
		private static bool anySolidFuel;
		private static bool lookupDirty = true;

		// Sparks thrown since the last step (by sources and by this tick's burns), consumed by it.
		private static readonly HashSet<int> sparkedNext = new HashSet<int>();
		// Cells whose burn came back lit since the last step: they spark their neighbours.
		private static readonly HashSet<int> litSinceStep = new HashSet<int>();
		// Each cell's step of its last lit burn. A burn's result lands about two steps after its draw
		// (the fuel draw, then the oxygen draw, each a frame), so "burning" is "lit within
		// BurningWindowSteps", not "lit last step" -- the first live run with mixtures counted every
		// one of its 583 draws as a fresh ignition under the one-step rule.
		private static readonly Dictionary<int, long> lastLitStep = new Dictionary<int, long>();
		private static readonly List<int> staleLit = new List<int>();
		private static long stepIndex;
		private const int BurningWindowSteps = 4;
		private static int burningCount;
		private static readonly HashSet<int> burningNow = new HashSet<int>();
		// Cells with a fuel draw or burn in flight, and how many: one per oxidiser the cell's burn
		// split across.
		private static readonly Dictionary<int, int> inFlight = new Dictionary<int, int>();
		private static int drawsInFlight;
		// The last TakeShares: one entry per oxidiser that takes a share of the fuel.
		private static readonly List<Share> shares = new List<Share>(4);
		// TryBurnTile's best face's shares, kept while the other faces are read.
		private static readonly List<Share> faceShares = new List<Share>(4);
		// Debris chunks (by instance id) with a burn in flight.
		private static readonly HashSet<int> debrisInFlight = new HashSet<int>();
		// Candidates this step that were sparked (by a source or a burning neighbour), as opposed
		// to found hot by the auto-ignition scan. Labels the Ignited event only.
		private static readonly HashSet<int> sparkedSet = new HashSet<int>();
		private static readonly List<int> candidates = new List<int>();
		private static readonly HashSet<int> candidateSet = new HashSet<int>();

		private static bool installed;
		private static int streamIdx = -1;
		private static long subscribedAtTick = -1;
		private static bool strideWarned;
		private static float lastStepTime = -1f;
		private static Game owner;
		private static Action<global::Sim.MassConsumedCallback, object> drawnCallback;

		private sealed class Draw
		{
			public int Cell;
			public SimHashes Fuel;
			public bool Auto;
			public float TemperatureK;

			// Where the burn runs: the cell itself for a gas, the gas cell at its face for a tile.
			public int BurnCell;
			public bool Solid;

			// The oxidiser this draw's share burns with: one of those around the
			// burn that the fuel has a Combustion row for.
			public SimHashes Oxidiser;
		}

		private struct Share
		{
			public SimHashes Oxidiser;
			// Fuel kg this oxidiser can burn, after the shares are scaled to the fuel.
			public float Reactable;
		}

		/// <summary>
		/// Raised for every <see cref="Spark"/> call, with the cell and its
		/// <see cref="Combustibility"/> -- for a visual's spark burst. Spread between burning cells
		/// does not raise it. A handler that throws is logged. Game thread.
		/// </summary>
		public static event Action<int, float> Sparked;

		/// <summary>Raised when a cell's burn comes back lit and the cell was not burning the step
		/// before. A handler that throws is logged. Game thread.</summary>
		public static event Action<IgnitionEvent> Ignited;

		/// <summary>Whether <see cref="Install"/> has run.</summary>
		public static bool Installed
		{
			get { return installed; }
		}

		/// <summary>Where the last step's auto-ignition candidates came from.</summary>
		public static IgnitionScanSource ScanSource { get; private set; }

		/// <summary>Cells with a lit burn in the last few steps (a burn's result lands about two
		/// steps after it starts).</summary>
		public static int BurningCells
		{
			get { return burningCount; }
		}

		/// <summary>Fuel draws in flight.</summary>
		public static int PendingDraws
		{
			get { return drawsInFlight; }
		}

		/// <summary>Every <see cref="Spark"/> call since <see cref="ResetTotals"/>.</summary>
		public static long Sparks { get; private set; }

		/// <summary><see cref="Ignited"/> events since <see cref="ResetTotals"/>.</summary>
		public static long Ignitions { get; private set; }

		/// <summary>Fuel draws issued since <see cref="ResetTotals"/>.</summary>
		public static long DrawsIssued { get; private set; }

		/// <summary>Fuel taken out of the world to burn, kg, since <see cref="ResetTotals"/>.</summary>
		public static double FuelDrawnKg { get; private set; }

		/// <summary>Drawn fuel put back because its burn went out, kg.</summary>
		public static double FuelReturnedKg { get; private set; }

		/// <summary>Returned fuel sent to a neighbouring gas cell because the draw's own cell had
		/// turned liquid or solid while the draw was in flight.</summary>
		public static long ReturnsRedirected { get; private set; }

		/// <summary>Returned fuel with no gas or vacuum cell within two of its draw: sent to the
		/// draw's cell anyway, where the sim may delete it. Should stay 0.</summary>
		public static long ReturnsBlocked { get; private set; }

		/// <summary>Cells the last step considered (sparked, spread and auto together).</summary>
		public static int LastCandidates { get; private set; }

		/// <summary>Auto-ignition candidates the last step saw.</summary>
		public static int LastAutoCandidates { get; private set; }

		/// <summary>Fuel draws issued against a mixed (promoted) cell's fuel species, since
		/// <see cref="ResetTotals"/>.</summary>
		public static long MixtureBurns { get; private set; }

		/// <summary><c>sim.autoignition</c> records the sim dropped for want of room.</summary>
		public static long DroppedRecords { get; private set; }

		/// <summary>Burns of a SOLID fuel, tile or debris, since <see cref="ResetTotals"/>.</summary>
		public static long SolidBurns { get; private set; }

		/// <summary>Burns split over two or more oxidisers at once (Stationeers' split, framework
		/// 0.114): one per cell, tile or chunk whose step drew more than one share, since
		/// <see cref="ResetTotals"/>.</summary>
		public static long SplitBurns { get; private set; }

		/// <summary>
		/// Arm ignition. Installs <see cref="Combustion"/> (which it burns through) and the per-tick
		/// binder, and pushes the auto-ignition table to the sim at every opening. Idempotent; call
		/// from a mod's OnLoad with its Harmony instance.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			Combustion.Install(harmony);
			SimExtRegistrar.Install(harmony);
			SimExtRegistrar.Opening += PushToSim;
			SimExtFrame.Bound += Step;
			Combustion.Burned += OnBurned;
			if (!oxidisers.ContainsKey(SimHashes.Oxygen))
			{
				oxidisers[SimHashes.Oxygen] = 1f;
			}
			installed = true;
		}

		/// <summary>
		/// Add or replace <paramref name="fuel"/>'s auto-ignition row. The fuel must be a GAS or
		/// a SOLID with a <see cref="Combustion"/> row, or it never burns (logged at
		/// the first step that meets it). A liquid is not burned.
		/// Pushed to the sim at the next opening, and at once if a sim is running.
		/// </summary>
		public static void SetAutoIgnition(SimHashes fuel, float autoIgnitionK, float minKg)
		{
			if (!(autoIgnitionK > 0f) || float.IsInfinity(autoIgnitionK) || !(minKg >= 0f))
			{
				FrameworkLog.Error("Ignition.SetAutoIgnition(" + fuel + "): needs K > 0 and minKg >= 0");
				return;
			}
			rows[fuel] = new AutoIgnitionRow { Fuel = fuel, AutoIgnitionK = autoIgnitionK, MinKg = minKg };
			lookupDirty = true;
			PushToSim();
		}

		/// <summary>
		/// Mark <paramref name="element"/> as an oxidiser with weight <paramref name="weight"/>
		/// (0 removes it). Oxygen is one at <see cref="Install"/>. A fuel burns with every oxidiser
		/// around it that it has a <see cref="Combustion"/> row for, each taking a
		/// share as Stationeers splits a burn; an oxidiser it has no row for (methane beside
		/// chlorine) is no oxidiser to it, and alone it burns nothing. The weight is pushed to the
		/// sim's <c>sim.oxidiser</c> attribute, which the native auto-ignition scan reads; the
		/// managed side treats any weight above 0 alike.
		/// </summary>
		public static void SetOxidiser(SimHashes element, float weight)
		{
			if (weight > 0f && !float.IsInfinity(weight))
			{
				oxidisers[element] = weight;
			}
			else
			{
				oxidisers.Remove(element);
			}
			lookupDirty = true;
			PushToSim();
		}

		/// <summary>Every auto-ignition row.</summary>
		public static IEnumerable<AutoIgnitionRow> AutoIgnitionRows
		{
			get { return rows.Values; }
		}

		/// <summary><paramref name="fuel"/>'s auto-ignition row, if it has one.</summary>
		public static bool TryGetAutoIgnition(SimHashes fuel, out AutoIgnitionRow row)
		{
			return rows.TryGetValue(fuel, out row);
		}

		/// <summary>
		/// Throw a spark at <paramref name="cell"/>: on the next step, every fuel-gas cell in its 3x3
		/// with an oxidiser beside it burns. One step's life, as Stationeers' flag.
		/// <paramref name="source"/> is for logs and handlers; not interpreted.
		/// </summary>
		public static void Spark(int cell, string source = null)
		{
			if (!Grid.IsValidCell(cell))
			{
				return;
			}
			CheckOwner();
			sparkedNext.Add(cell);
			Sparks++;
			Action<int, float> h = Sparked;
			if (h == null)
			{
				return;
			}
			try
			{
				h(cell, Combustibility(cell));
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Ignition: a Sparked handler threw (source " + source + "): " + e);
			}
		}

		/// <summary>Whether <paramref name="cell"/> has a spark waiting for the next step.</summary>
		public static bool IsSparked(int cell)
		{
			CheckOwner();
			return sparkedNext.Contains(cell);
		}

		/// <summary>Whether <paramref name="cell"/> had a lit burn in the last few steps.</summary>
		public static bool IsBurning(int cell)
		{
			CheckOwner();
			long at;
			return lastLitStep.TryGetValue(cell, out at) && stepIndex - at <= BurningWindowSteps;
		}

		/// <summary>
		/// How close the air around <paramref name="cell"/> is to a flash, 0..1: in its 5x5, the
		/// fuel gas that has oxygen to burn with, <c>min(fuel, oxygen / need)</c> for the most
		/// plentiful fuel, over <see cref="CombustibilityFullKg"/>. What a visual scales its sparks
		/// by; the burn itself never reads it.
		/// </summary>
		public static float Combustibility(int cell)
		{
			if (!Grid.IsValidCell(cell))
			{
				return 0f;
			}
			EnsureLookup();
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			float bestFuel = 0f;
			int bestIdx = -1;
			// Totals for the first two fuel elements met; a third in one 5x5 is ignored. Two is
			// already rare, and a per-call map is not worth it for a visual.
			int idxA = -1, idxB = -1;
			float kgA = 0f, kgB = 0f;
			for (int dy = -2; dy <= 2; dy++)
			{
				for (int dx = -2; dx <= 2; dx++)
				{
					int c = Grid.XYToCell(x + dx, y + dy);
					if (!Grid.IsValidCell(c))
					{
						continue;
					}
					if (Grid.Solid[c])
					{
						continue;
					}
					AddOxidiserAt(c);
					int e;
					float m;
					bool unusedMixed;
					if (FuelAt(c, out e, out m, out unusedMixed) || (e >= 0 && m > 0f))
					{
						if (idxA < 0 || idxA == e)
						{
							idxA = e;
							kgA += m;
						}
						else if (idxB < 0 || idxB == e)
						{
							idxB = e;
							kgB += m;
						}
					}
				}
			}
			if (idxA >= 0)
			{
				bestIdx = kgB > kgA ? idxB : idxA;
				bestFuel = Mathf.Max(kgA, kgB);
			}
			if (bestIdx < 0)
			{
				ClearOxidisers();
				return 0f;
			}
			float unusedKg;
			float reactable = TakeShares(ElementLoader.elements[bestIdx].id, bestFuel, out unusedKg);
			if (!(reactable > 0f))
			{
				return 0f;
			}
			float full = CombustibilityFullKg > 0f ? CombustibilityFullKg : 0.5f;
			return Mathf.Clamp01(reactable / full);
		}

		/// <summary>
		/// Stationeers' <c>GetCombustionMultiplierCurved</c> at <paramref name="temperatureK"/>: the
		/// fraction of the reactable mix that burns in one 0.5 s Stationeers tick, 0..0.2.
		/// </summary>
		public static float RatePerStationeersTick(float temperatureK)
		{
			double x = temperatureK + 273.15;
			if (!(x > 0.0))
			{
				return 0.2f;
			}
			double r = 0.05 + 1.0 / Math.Pow(0.002 * x, 1.6);
			return (float)(Math.Max(0.0, Math.Min(1.0, r)) / 5.0);
		}

		/// <summary><see cref="RatePerStationeersTick"/> compounded over
		/// <paramref name="seconds"/> of game time.</summary>
		public static float FractionOver(float temperatureK, float seconds)
		{
			if (!(seconds > 0f))
			{
				return 0f;
			}
			float r = RatePerStationeersTick(temperatureK);
			return 1f - Mathf.Pow(1f - r, seconds / StationeersTickSeconds);
		}

		/// <summary>Zero the counters, for a rig starting its window.</summary>
		public static void ResetTotals()
		{
			Sparks = 0;
			Ignitions = 0;
			DrawsIssued = 0;
			FuelDrawnKg = 0.0;
			FuelReturnedKg = 0.0;
			ReturnsRedirected = 0;
			ReturnsBlocked = 0;
			MixtureBurns = 0;
			DroppedRecords = 0;
			SolidBurns = 0;
			SplitBurns = 0;
		}

		// ------------------------------------------------------------------------------- the step

		private static void Step()
		{
			if (Game.Instance == null || GameClock.Instance == null)
			{
				return;
			}
			CheckOwner();
			if (!Enabled)
			{
				sparkedNext.Clear();
				litSinceStep.Clear();
				lastLitStep.Clear();
				burningCount = 0;
				lastStepTime = -1f;
				return;
			}
			EnsureLookup();
			float now = GameClock.Instance.GetTime();
			float dt = lastStepTime < 0f ? 0.2f : now - lastStepTime;
			lastStepTime = now;
			if (!(dt > 0f))
			{
				return;
			}
			dt = Mathf.Min(dt, 1f);

			// The burns that came back lit since the last step become this step's burning set and
			// spark their orthogonal neighbours.
			burningNow.Clear();
			foreach (int c in litSinceStep)
			{
				burningNow.Add(c);
			}
			litSinceStep.Clear();

			candidates.Clear();
			candidateSet.Clear();

			foreach (int c in burningNow)
			{
				// The orthogonal neighbours are sparked; a spark reaches its 3x3. Together that is
				// the 5x5 less its corners.
				SparkReach(Grid.CellAbove(c));
				SparkReach(Grid.CellBelow(c));
				SparkReach(Grid.CellLeft(c));
				SparkReach(Grid.CellRight(c));
			}
			foreach (int s in sparkedNext)
			{
				SparkReach(s);
			}
			sparkedNext.Clear();

			sparkedSet.Clear();
			for (int i = 0; i < candidates.Count; i++)
			{
				sparkedSet.Add(candidates[i]);
			}
			CollectAutoIgnition();
			candidates.Sort();
			LastCandidates = candidates.Count;

			for (int i = 0; i < candidates.Count; i++)
			{
				TryBurn(candidates[i], dt);
			}
			if (anySolidFuel)
			{
				BurnDebris(dt);
			}

			stepIndex++;
			staleLit.Clear();
			foreach (KeyValuePair<int, long> kv in lastLitStep)
			{
				if (stepIndex - kv.Value > BurningWindowSteps)
				{
					staleLit.Add(kv.Key);
				}
			}
			for (int i = 0; i < staleLit.Count; i++)
			{
				lastLitStep.Remove(staleLit[i]);
			}
			burningCount = lastLitStep.Count;
		}

		private static void SparkReach(int cell)
		{
			if (!Grid.IsValidCell(cell))
			{
				return;
			}
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			for (int dy = -1; dy <= 1; dy++)
			{
				for (int dx = -1; dx <= 1; dx++)
				{
					AddCandidate(Grid.XYToCell(x + dx, y + dy));
				}
			}
		}

		private static void AddCandidate(int cell)
		{
			if (Grid.IsValidCell(cell) && candidateSet.Add(cell))
			{
				candidates.Add(cell);
			}
		}

		private static void CollectAutoIgnition()
		{
			LastAutoCandidates = 0;
			if (rows.Count == 0)
			{
				return;
			}
			if (TryNativeCandidates())
			{
				ScanSource = IgnitionScanSource.Native;
				return;
			}
			ScanSource = IgnitionScanSource.Managed;
			int n = Grid.CellCount;
			for (int c = 0; c < n; c++)
			{
				int e = Grid.ElementIdx[c];
				if (e >= isFuelGas.Length || !(isFuelGas[e] || isFuelSolid[e]))
				{
					continue;
				}
				float m = Grid.Mass[c];
				if (!(m > 0f) || m < minKg[e] || !(Grid.Temperature[c] > autoK[e]))
				{
					continue;
				}
				AddCandidate(c);
				LastAutoCandidates++;
			}
		}

		private static bool TryNativeCandidates()
		{
			if (streamIdx < 0)
			{
				streamIdx = SimExtEventStreams.Find(AutoIgnitionStream);
				if (streamIdx < 0)
				{
					return false;
				}
			}
			SimExtFrame.PublishedStream stream;
			if (!SimExtFrame.TryGetStream(AutoIgnitionStream, out stream))
			{
				// Subscription lands two binds later, and a re-initialised sim forgets it. Until the
				// stream shows up, the managed walk covers the gap.
				if (subscribedAtTick < 0 || SimExtFrame.TickId - subscribedAtTick > 4)
				{
					SimExtEventStreams.Subscribe(streamIdx, true);
					subscribedAtTick = SimExtFrame.TickId;
				}
				return false;
			}
			if (!stream.IsCurrent)
			{
				// Bound but no record table this frame (a frame that ran no substep). Nothing new
				// can be hot that was not hot a frame ago, and it burned then.
				return true;
			}
			if (stream.Stride != RecordBytes)
			{
				if (!strideWarned)
				{
					strideWarned = true;
					FrameworkLog.Error("Ignition: " + AutoIgnitionStream + " has stride " + stream.Stride
						+ ", expected " + RecordBytes + ". Falling back to the managed scan.");
				}
				return false;
			}
			DroppedRecords += stream.Dropped;
			for (int i = 0; i < stream.Count; i++)
			{
				int o = i * RecordBytes;
				int cell = Marshal.ReadInt32(stream.Data, o);
				if (!Grid.IsValidCell(cell))
				{
					continue;
				}
				AddCandidate(cell);
				LastAutoCandidates++;
			}
			return true;
		}

		private static void TryBurn(int cell, float dt)
		{
			if (inFlight.ContainsKey(cell))
			{
				return;
			}
			if (Grid.Solid[cell])
			{
				TryBurnTile(cell, dt);
				return;
			}
			int e;
			float fuelKg;
			bool mixed;
			if (!FuelAt(cell, out e, out fuelKg, out mixed))
			{
				return;
			}
			SimHashes fuel = ElementLoader.elements[e].id;
			AddOxidiserAround(cell);
			float unusedKg;
			if (!(TakeShares(fuel, fuelKg, out unusedKg) > 0f))
			{
				return;
			}
			float t = Grid.Temperature[cell];
			float fraction = FractionOver(t, dt);
			int drew = 0;
			for (int i = 0; i < shares.Count; i++)
			{
				Share share = shares[i];
				// PREMIXED FLASHES: a cell holding fuel
				// and oxidiser together burns its whole reactable mix this step. Fuel that only
				// touches oxidiser next door keeps Stationeers' curve -- a steady burner flame.
				bool premixed = mixed && MixtureHolds(cell, share.Oxidiser);
				float kg = premixed && PremixedFlashes ? share.Reactable : share.Reactable * fraction;
				if (!(kg >= MinBurnKg))
				{
					continue;
				}
				IssueDraw(cell, cell, fuel, share.Oxidiser, kg, t, false);
				if (mixed)
				{
					MixtureBurns++;
				}
				drew++;
			}
			if (drew > 1)
			{
				SplitBurns++;
			}
			if (drew > 0 && SpreadAtDraw && SparkFromBurns)
			{
				// Sparked next step; each reaches its 3x3 (see SpreadAtDraw).
				sparkedNext.Add(Grid.CellAbove(cell));
				sparkedNext.Add(Grid.CellBelow(cell));
				sparkedNext.Add(Grid.CellLeft(cell));
				sparkedNext.Add(Grid.CellRight(cell));
			}
		}

		// A fuel TILE burns at its face: the orthogonal gas cell with the most oxidiser around it.
		private static void TryBurnTile(int cell, float dt)
		{
			int e = Grid.ElementIdx[cell];
			if (e >= isFuelSolid.Length || !isFuelSolid[e])
			{
				return;
			}
			float fuelKg = Grid.Mass[cell];
			if (!(fuelKg > 0f) || fuelKg < minKg[e])
			{
				return;
			}
			SimHashes fuel = ElementLoader.elements[e].id;
			int face = -1;
			float oxygen = 0f;
			int[] sides = { Grid.CellAbove(cell), Grid.CellLeft(cell), Grid.CellRight(cell),
				Grid.CellBelow(cell) };
			for (int i = 0; i < sides.Length; i++)
			{
				int c = sides[i];
				if (!TakesGas(c))
				{
					continue;
				}
				AddOxidiserAt(c);
				AddOxidiserAround(c);
				// The face with the most oxidiser the fuel has rows for, as before the split; its
				// shares are kept.
				float o;
				TakeShares(fuel, fuelKg, out o);
				if (o > oxygen)
				{
					oxygen = o;
					face = c;
					faceShares.Clear();
					faceShares.AddRange(shares);
				}
			}
			if (face < 0 || !(oxygen > 0f))
			{
				return;
			}
			float t = Grid.Temperature[cell];
			float fraction = FractionOver(t, dt);
			int drew = 0;
			for (int i = 0; i < faceShares.Count; i++)
			{
				float kg = faceShares[i].Reactable * fraction;
				if (!(kg >= MinBurnKg))
				{
					continue;
				}
				// Radius 1, the tile alone: the sim floods solid cells for a solid element.
				IssueDraw(cell, face, fuel, faceShares[i].Oxidiser, kg, t, true);
				SolidBurns++;
				drew++;
			}
			if (drew > 1)
			{
				SplitBurns++;
			}
			if (drew > 0 && SpreadAtDraw && SparkFromBurns)
			{
				SparkSides(face);
			}
		}

		/// <summary>
		/// Debris of a solid fuel lying in the world burns where it lies: hot past its auto-ignition
		/// point, or in a cell a spark or a burning neighbour reached this step. One burn per chunk in
		/// flight. The fuel comes off the chunk's own mass; nothing is drawn through the sim.
		/// </summary>
		private static void BurnDebris(float dt)
		{
			List<Pickupable> items = Components.Pickupables.Items;
			for (int i = 0; i < items.Count; i++)
			{
				Pickupable p = items[i];
				if (p == null || p.storage != null)
				{
					continue;
				}
				PrimaryElement pe = p.PrimaryElement;
				if (pe == null)
				{
					continue;
				}
				Element el = pe.Element;
				if (el == null || el.idx >= isFuelSolid.Length || !isFuelSolid[el.idx])
				{
					continue;
				}
				int id = p.GetInstanceID();
				int cell = p.cachedCell;
				if (debrisInFlight.Contains(id) || !Grid.IsValidCell(cell) || !TakesGas(cell))
				{
					continue;
				}
				float m = pe.Mass;
				float t = pe.Temperature;
				bool sparked = candidateSet.Contains(cell);
				if (!(m > 0f) || m < minKg[el.idx] || !(sparked || t > autoK[el.idx]))
				{
					continue;
				}
				AddOxidiserAt(cell);
				AddOxidiserAround(cell);
				float unusedKg;
				if (!(TakeShares(el.id, m, out unusedKg) > 0f))
				{
					continue;
				}
				float fraction = FractionOver(t, dt);
				float total = 0f;
				int n = 0;
				for (int s = 0; s < shares.Count; s++)
				{
					float kg = shares[s].Reactable * fraction;
					if (kg >= MinBurnKg)
					{
						chunkShares[n] = new Share { Oxidiser = shares[s].Oxidiser, Reactable = kg };
						total += kg;
						n++;
						if (n == chunkShares.Length)
						{
							break;
						}
					}
				}
				if (n == 0)
				{
					continue;
				}
				BurnChunk(p, pe, el.id, n, total, cell, t, !sparked);
			}
		}

		// Up to this many oxidisers burn one chunk at once; a fifth around one chunk is left for the
		// next step.
		private static readonly Share[] chunkShares = new Share[4];

		// The first n of chunkShares, Reactable as the kg each burns, total their sum.
		private static void BurnChunk(Pickupable p, PrimaryElement pe, SimHashes fuel, int n,
			float total, int cell, float t, bool auto)
		{
			int id = p.GetInstanceID();
			bool whole = pe.Mass - total < MinBurnKg;
			// A chunk burned whole is split over the shares in their proportions; the last takes
			// what the others leave, so the kg add up to the chunk's mass exactly.
			float scale = whole ? pe.Mass / total : 1f;
			float chunkKg = whole ? pe.Mass : total;
			debrisInFlight.Add(id);
			FuelDrawnKg += chunkKg;
			if (whole)
			{
				Util.KDestroyGameObject(p.gameObject);
			}
			else
			{
				pe.Mass -= chunkKg;
			}
			Pickupable back = whole ? null : p;
			if (n > 1)
			{
				SplitBurns++;
			}
			var left = new int[] { n };
			float given = 0f;
			for (int i = 0; i < n; i++)
			{
				SimHashes oxidiser = chunkShares[i].Oxidiser;
				float kg = i == n - 1 ? chunkKg - given : chunkShares[i].Reactable * scale;
				given += kg;
				DrawsIssued++;
				SolidBurns++;
				bool sent = Combustion.BurnAt(cell, fuel, oxidiser, kg, t, OxygenRadius, r =>
				{
					if (--left[0] == 0)
					{
						debrisInFlight.Remove(id);
					}
					if (r.Extinguished)
					{
						ReturnChunk(back, fuel, cell, kg, t);
						return;
					}
					MarkLit(cell, fuel, auto, t);
				});
				if (!sent)
				{
					if (--left[0] == 0)
					{
						debrisInFlight.Remove(id);
					}
					ReturnChunk(back, fuel, cell, kg, t);
				}
			}
			if (SpreadAtDraw && SparkFromBurns)
			{
				SparkSides(cell);
			}
		}

		// Unburned solid fuel goes back on its chunk if the chunk is still there, else it is
		// dropped as a new one where the burn was.
		private static void ReturnChunk(Pickupable p, SimHashes fuel, int cell, float kg, float t)
		{
			FuelReturnedKg += kg;
			if (p != null && p.PrimaryElement != null)
			{
				p.PrimaryElement.Mass += kg;
				return;
			}
			DropSolid(fuel, cell, kg, t);
		}

		private static void DropSolid(SimHashes fuel, int cell, float kg, float t)
		{
			Element el = ElementLoader.FindElementByHash(fuel);
			if (el == null || el.substance == null)
			{
				ReturnsBlocked++;
				return;
			}
			el.substance.SpawnResource(Grid.CellToPosCCC(cell, Grid.SceneLayer.Ore), kg, t,
				byte.MaxValue, 0);
		}

		private static void SparkSides(int cell)
		{
			sparkedNext.Add(Grid.CellAbove(cell));
			sparkedNext.Add(Grid.CellBelow(cell));
			sparkedNext.Add(Grid.CellLeft(cell));
			sparkedNext.Add(Grid.CellRight(cell));
		}

		private static void MarkLit(int cell, SimHashes fuel, bool auto, float temperatureK)
		{
			litSinceStep.Add(cell);
			bool fresh = !lastLitStep.ContainsKey(cell);
			lastLitStep[cell] = stepIndex;
			if (fresh)
			{
				Ignitions++;
				RaiseIgnited(new IgnitionEvent
				{
					Cell = cell,
					Fuel = fuel,
					Auto = auto,
					TemperatureK = temperatureK,
				});
			}
		}

		// The eight neighbours' oxidisers plus the cell's own mixture's (Stationeers' own case:
		// oxidiser in the same atmosphere).
		private static void AddOxidiserAround(int cell)
		{
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			for (int dy = -1; dy <= 1; dy++)
			{
				for (int dx = -1; dx <= 1; dx++)
				{
					if (dx == 0 && dy == 0)
					{
						continue;
					}
					int c = Grid.XYToCell(x + dx, y + dy);
					if (!Grid.IsValidCell(c))
					{
						continue;
					}
					AddOxidiserAt(c);
				}
			}
			if (GasMixtureFacade.ReadComposition(cell, species, speciesKg) > 0)
			{
				AddOxidiserAt(cell);
			}
		}

		private static readonly ushort[] species = new ushort[GasMixtureFacade.MaxSpeciesPerCell];
		private static readonly float[] speciesKg = new float[GasMixtureFacade.MaxSpeciesPerCell];

		// The cell's burnable fuel: its most plentiful fuel-gas species if it is a mixture, else its
		// element; at or over that fuel's minimum.
		private static bool FuelAt(int cell, out int fuelIdx, out float fuelKg, out bool mixed)
		{
			fuelIdx = -1;
			fuelKg = 0f;
			int n = GasMixtureFacade.ReadComposition(cell, species, speciesKg);
			mixed = n > 0;
			if (mixed)
			{
				for (int i = 0; i < n; i++)
				{
					int s = species[i];
					if (s < isFuelGas.Length && isFuelGas[s] && speciesKg[i] > fuelKg)
					{
						fuelIdx = s;
						fuelKg = speciesKg[i];
					}
				}
			}
			else
			{
				int e = Grid.ElementIdx[cell];
				if (e < isFuelGas.Length && isFuelGas[e])
				{
					fuelIdx = e;
					fuelKg = Grid.Mass[cell];
				}
			}
			return fuelIdx >= 0 && fuelKg > 0f && fuelKg >= minKg[fuelIdx];
		}

		// Oxidiser mass in a cell, per oxidiser: its mixture's oxidiser species, or its element.
		private static void AddOxidiserAt(int cell)
		{
			int n = GasMixtureFacade.ReadComposition(cell, species, speciesKg);
			if (n > 0)
			{
				for (int i = 0; i < n; i++)
				{
					int s = species[i];
					if (s < oxidiserWeight.Length && oxidiserWeight[s] > 0f)
					{
						AddOxidiser(s, speciesKg[i]);
					}
				}
				return;
			}
			int e = Grid.ElementIdx[cell];
			if (e < oxidiserWeight.Length && oxidiserWeight[e] > 0f)
			{
				AddOxidiser(e, Grid.Mass[cell]);
			}
		}

		private static void AddOxidiser(int idx, float kg)
		{
			if (!(kg > 0f) || idx >= oxKg.Length)
			{
				return;
			}
			if (oxKg[idx] == 0f)
			{
				oxTouched.Add(idx);
			}
			oxKg[idx] += kg;
		}

		// STATIONEERS' SPLIT (as Stationeers' GasMixture combustion). Of
		// the oxidisers summed since the last take, every one that <paramref name="fuel"/> has a
		// Combustion row for takes a share of <paramref name="fuelKg"/>: as much as it alone could
		// burn (all of it, or its kg over the kg a kg of fuel needs) -- Stationeers' per-oxidiser
		// scale min(1, oxidiser / demand). When the shares add past the fuel they are scaled down
		// together, Stationeers' per-fuel scale. Fills shares (in the order the oxidisers were
		// met) and returns the fuel they burn together; oxidiserKg is the oxidiser with rows summed.
		// One oxidiser gives the one share min(fuelKg, kg / need), the reactable read before the
		// split. Zeroes the sums.
		private static float TakeShares(SimHashes fuel, float fuelKg, out float oxidiserKg)
		{
			shares.Clear();
			oxidiserKg = 0f;
			double total = 0.0;
			for (int i = 0; i < oxTouched.Count; i++)
			{
				int idx = oxTouched[i];
				float kg = oxKg[idx];
				oxKg[idx] = 0f;
				if (!(kg > 0f))
				{
					continue;
				}
				SimHashes id = ElementLoader.elements[idx].id;
				CombustionFuel unused;
				if (!Combustion.TryGet(fuel, id, out unused))
				{
					continue;
				}
				float need = Combustion.OxidiserNeededKg(fuel, id, 1f);
				float reactable = need > 0f ? Mathf.Min(fuelKg, kg / need) : fuelKg;
				shares.Add(new Share { Oxidiser = id, Reactable = reactable });
				oxidiserKg += kg;
				total += reactable;
			}
			oxTouched.Clear();
			if (shares.Count > 1 && total > fuelKg)
			{
				double scale = fuelKg / total;
				total = 0.0;
				for (int i = 0; i < shares.Count; i++)
				{
					Share share = shares[i];
					share.Reactable = (float)(share.Reactable * scale);
					shares[i] = share;
					total += share.Reactable;
				}
			}
			return (float)total;
		}

		// One fuel draw for one oxidiser's share: the fuel comes out of cell (radius 1), the burn
		// runs at burnCell.
		private static void IssueDraw(int cell, int burnCell, SimHashes fuel, SimHashes oxidiser,
			float kg, float t, bool solid)
		{
			if (drawnCallback == null)
			{
				drawnCallback = OnFuelDrawn;
			}
			var draw = new Draw { Cell = cell, Fuel = fuel, Auto = !sparkedSet.Contains(cell),
				TemperatureK = t, BurnCell = burnCell, Solid = solid, Oxidiser = oxidiser };
			var handle = Game.Instance.massConsumedCallbackManager.Add(drawnCallback, draw, "Ignition");
			Hold(cell);
			DrawsIssued++;
			SimMessages.ConsumeMass(cell, fuel, kg, 1, handle.index);
		}

		private static void Hold(int cell)
		{
			int n;
			inFlight.TryGetValue(cell, out n);
			inFlight[cell] = n + 1;
			drawsInFlight++;
		}

		private static void Release(int cell)
		{
			int n;
			if (!inFlight.TryGetValue(cell, out n))
			{
				return;
			}
			if (n <= 1)
			{
				inFlight.Remove(cell);
			}
			else
			{
				inFlight[cell] = n - 1;
			}
			drawsInFlight--;
		}

		private static void ClearOxidisers()
		{
			for (int i = 0; i < oxTouched.Count; i++)
			{
				oxKg[oxTouched[i]] = 0f;
			}
			oxTouched.Clear();
		}

		// Whether the cell's mixture holds any of <paramref name="element"/>.
		private static bool MixtureHolds(int cell, SimHashes element)
		{
			int n = GasMixtureFacade.ReadComposition(cell, species, speciesKg);
			for (int i = 0; i < n; i++)
			{
				int s = species[i];
				if (speciesKg[i] > 0f && s < ElementLoader.elements.Count
					&& ElementLoader.elements[s].id == element)
				{
					return true;
				}
			}
			return false;
		}

		private static void OnFuelDrawn(global::Sim.MassConsumedCallback cb, object data)
		{
			var draw = data as Draw;
			if (draw == null)
			{
				return;
			}
			if (!ReferenceEquals(owner, Game.Instance))
			{
				return;
			}
			float drawn = cb.mass > 0f ? cb.mass : 0f;
			if (!(drawn > 0f))
			{
				Release(draw.Cell);
				return;
			}
			FuelDrawnKg += drawn;
			float t = cb.temperature > 0f ? cb.temperature : draw.TemperatureK;
			bool sent = Combustion.BurnAt(draw.BurnCell, draw.Fuel, draw.Oxidiser, drawn, t,
				OxygenRadius, r =>
			{
				Release(draw.Cell);
				if (r.Extinguished)
				{
					ReturnDrawn(draw, drawn, t);
					return;
				}
				MarkLit(draw.Cell, draw.Fuel, draw.Auto, draw.TemperatureK);
			});
			if (!sent)
			{
				Release(draw.Cell);
				ReturnDrawn(draw, drawn, t);
			}
		}

		// A gas goes back into the nearest cell that takes gas; a tile's fuel is dropped as debris
		// at the face it burned at, never added into a cell the draw may have emptied to vacuum.
		private static void ReturnDrawn(Draw draw, float kg, float temperatureK)
		{
			if (!draw.Solid)
			{
				Return(draw.Cell, draw.Fuel, kg, temperatureK);
				return;
			}
			FuelReturnedKg += kg;
			DropSolid(draw.Fuel, draw.BurnCell, kg, temperatureK);
		}

		// Combustion raises Burned before a burn's own callback, so one of Ignition's burns still
		// has its cell in flight here and is told apart by that.
		private static void OnBurned(int cell, BurnResult r)
		{
			if (!SparkFromBurns || r.Extinguished || inFlight.ContainsKey(cell) || !Grid.IsValidCell(cell))
			{
				return;
			}
			CheckOwner();
			sparkedNext.Add(cell);
		}

		private static void Return(int cell, SimHashes fuel, float kg, float temperatureK)
		{
			FuelReturnedKg += kg;
			// The cell the fuel was drawn from may have turned liquid (or solid) while the draw was
			// in flight -- DOUSE floods a burning box. A gas added into a liquid cell that cannot
			// displace it is deleted by the sim (AddIntoBlockedCell), so the fuel goes back into
			// the nearest gas or vacuum cell instead, upward first.
			int target = ReturnCell(cell);
			if (target < 0)
			{
				ReturnsBlocked++;
				target = cell;
			}
			else if (target != cell)
			{
				ReturnsRedirected++;
			}
			SimMessages.AddRemoveSubstance(target, fuel, CellEventLogger.Instance.ExhaustSimUpdate, kg,
				temperatureK, byte.MaxValue, 0);
		}

		// Shared with Combustion, whose products and refunded oxygen are gas adds too.
		internal static bool TakesGas(int c)
		{
			return Grid.IsValidCell(c) && !Grid.Solid[c] && !Grid.IsLiquid(c);
		}

		// The draw's own cell if it still takes gas; else the nearest cell within two that does,
		// rows above before the row and the rows below; -1 if none.
		internal static int ReturnCell(int cell)
		{
			if (TakesGas(cell))
			{
				return cell;
			}
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			for (int r = 1; r <= 2; r++)
			{
				for (int dy = r; dy >= -r; dy--)
				{
					for (int dx = -r; dx <= r; dx++)
					{
						if (System.Math.Max(System.Math.Abs(dx), System.Math.Abs(dy)) != r)
						{
							continue;
						}
						int c = Grid.XYToCell(x + dx, y + dy);
						if (TakesGas(c))
						{
							return c;
						}
					}
				}
			}
			return -1;
		}

		private static void RaiseIgnited(IgnitionEvent ev)
		{
			Action<IgnitionEvent> h = Ignited;
			if (h == null)
			{
				return;
			}
			try
			{
				h(ev);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Ignition: an Ignited handler threw: " + e);
			}
		}

		// ------------------------------------------------------------------------- table + sim push

		private static void EnsureLookup()
		{
			int n = ElementLoader.elements != null ? ElementLoader.elements.Count : 0;
			if (!lookupDirty && isFuelGas.Length == n)
			{
				return;
			}
			autoK = new float[n];
			minKg = new float[n];
			oxidiserWeight = new float[n];
			oxKg = new float[n];
			oxTouched.Clear();
			isFuelGas = new bool[n];
			isFuelSolid = new bool[n];
			anySolidFuel = false;
			for (int i = 0; i < n; i++)
			{
				Element el = ElementLoader.elements[i];
				AutoIgnitionRow row;
				if (rows.TryGetValue(el.id, out row))
				{
					bool burnable = el.IsGas || el.IsSolid;
					if (!burnable || !Combustion.IsFuel(el.id))
					{
						FrameworkLog.Warn("Ignition: " + el.id + " has an auto-ignition row but is "
							+ (burnable ? "not a Combustion fuel" : "a liquid (register C21)")
							+ "; it will not burn");
					}
					else
					{
						isFuelGas[i] = el.IsGas;
						isFuelSolid[i] = el.IsSolid;
						anySolidFuel |= el.IsSolid;
						autoK[i] = row.AutoIgnitionK;
						minKg[i] = row.MinKg;
					}
				}
				float w;
				if (oxidisers.TryGetValue(el.id, out w))
				{
					oxidiserWeight[i] = w;
				}
			}
			lookupDirty = false;
		}

		private static void PushToSim()
		{
			int k = SimExtElementAttributes.Find(AutoIgnitionKAttribute);
			int m = SimExtElementAttributes.Find(AutoIgnitionMinKgAttribute);
			int o = SimExtElementAttributes.Find(OxidiserAttribute);
			if (k < 0 || m < 0 || o < 0)
			{
				// An older SimDLL, or no sim yet. The managed scan covers the first case; the
				// opening push covers the second.
				return;
			}
			foreach (AutoIgnitionRow row in rows.Values)
			{
				SimExtElementAttributes.SetFloat(k, row.Fuel, row.AutoIgnitionK);
				SimExtElementAttributes.SetFloat(m, row.Fuel, row.MinKg);
			}
			foreach (KeyValuePair<SimHashes, float> kv in oxidisers)
			{
				SimExtElementAttributes.SetFloat(o, kv.Key, kv.Value);
			}
		}

		// A new Game is a new world: no spark, fire or draw crosses into it.
		private static void CheckOwner()
		{
			if (ReferenceEquals(owner, Game.Instance))
			{
				return;
			}
			owner = Game.Instance;
			sparkedNext.Clear();
			litSinceStep.Clear();
			lastLitStep.Clear();
			burningCount = 0;
			burningNow.Clear();
			inFlight.Clear();
			drawsInFlight = 0;
			debrisInFlight.Clear();
			lastStepTime = -1f;
			subscribedAtTick = -1;
			streamIdx = -1;
		}
	}
}
